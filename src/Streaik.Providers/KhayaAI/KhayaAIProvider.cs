using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.KhayaAI;

public static class KhayaAIRegistration
{
    public static IServiceCollection AddKhayaAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, KhayaAIProvider.Id, "https://api.khaya.ai/");
        return services.AddProvider<KhayaAIProvider>(KhayaAIProvider.Id);
    }
}

internal sealed class KhayaAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IChatCompletionsProvider, INativeChatOptionsProvider, IStreamingSpeechProvider,
      ITranscriptionProvider, IStreamingTranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "khayaai";
    private const string Speech = "text-to-speech", Asr = "speech-recognition", Translation = "translation";
    private const string Cost = "X-Estimated-Credit-Cost";
    private static readonly HashSet<string> SpeechReserved = new(StringComparer.OrdinalIgnoreCase) { "model", "text", "input", "voice", "response_format", "stream_format" };
    private static readonly HashSet<string> AsrReserved = new(StringComparer.OrdinalIgnoreCase) { "model", "file", "audio", "response_format", "stream", "timestamp_granularities", "timestamp_granularities[]" };
    private static readonly HashSet<string> TranslationReserved = new(StringComparer.OrdinalIgnoreCase) { "model", "messages", "input", "text", "in", "stream", "tools", "tool_choice", "response_format" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { Length: > 0 } key) yield break;
        yield return Card(Translation, "Khaya Translation", "language", ["translate"]);
        yield return Card(Speech, "Khaya Text-to-Speech", "speech");
        yield return Card(Asr, "Khaya Speech Recognition", "transcription");
        using var client = clients.CreateClient(Id);
        var auth = NativeHttp.Bearer(key);
        var tts = NativeHttp.GetAsync<JsonElement>(client, "tts/v1/languages", auth, ct);
        var speakers = NativeHttp.GetAsync<JsonElement>(client, "tts/v1/speakers", auth, ct);
        var asr = NativeHttp.GetAsync<JsonElement>(client, "asr/v1/languages", auth, ct);
        var translation = NativeHttp.GetAsync<JsonElement>(client, "translate/v1/languages", auth, ct);
        await Task.WhenAll(tts, speakers, asr, translation);
        var voices = Array(Property(Property(await speakers, "speakers"), "Multilingual"))
            .Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!)
            .Where(ValidSegment).Distinct(StringComparer.Ordinal).ToArray();
        var speechLanguages = Property(await tts, "languages");
        if (speechLanguages.ValueKind == JsonValueKind.Object)
            foreach (var item in speechLanguages.EnumerateObject())
            {
                if (item.Value.ValueKind != JsonValueKind.String || item.Value.GetString() is not { } code || !ValidSegment(code)) continue;
                yield return Card($"{Speech}/{code}", $"Khaya Speech · {item.Name}", "speech");
                foreach (var voice in voices) yield return Card($"{Speech}/{code}/{voice}", $"Khaya Speech · {item.Name} · {voice}", "speech", ["voice"]);
            }
        foreach (var item in Array(Property(await asr, "languages")))
            if (String(item, "code") is { } code && ValidSegment(code))
                yield return Card($"{Asr}/{code}", $"Khaya Transcription · {String(item, "name") ?? code}", "transcription");
        var translationLanguages = Property(await translation, "languages");
        if (translationLanguages.ValueKind == JsonValueKind.Object && translationLanguages.TryGetProperty("eng", out _))
            foreach (var item in translationLanguages.EnumerateObject())
            {
                if (item.Name == "eng" || !ValidSegment(item.Name) || item.Value.ValueKind != JsonValueKind.String) continue;
                yield return Card($"{Translation}/eng-{item.Name}", $"Khaya · English → {item.Value.GetString()}", "language", ["translate"]);
                yield return Card($"{Translation}/{item.Name}-eng", $"Khaya · {item.Value.GetString()} → English", "language", ["translate"]);
            }
    }

    private static Model Card(string model, string name, string type, string[]? tags = null)
        => new() { Id = model, Name = name, Type = type, Tags = tags, OwnedBy = "KhayaAI" };

    public bool IsSpeechModel(string model) => HasPrefix(model, Speech, 3);
    public bool IsTranscriptionModel(string model) => HasPrefix(model, Asr, 2);

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, false, headers, ct);

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, true, headers, ct);

    private async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, bool streaming, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("Select a Khaya speech model.", 422);
        CheckText(request.Input);
        var parts = request.Model.Split('/');
        var options = Read(Id, request.AdditionalProperties, SpeechReserved, legacyMetadata: true);
        if (parts.Length > 1) Set(options, "language", parts[1]);
        if (parts.Length > 2) Set(options, "speaker_id", parts[2]);
        else DefaultText(options, "speaker_id", request.Voice);
        if (!options.TryGetValue("language", out var lang) || lang.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(lang.GetString()))
            throw new ProviderRequestException("Khaya speech requires a language.", 422);
        if (!options.ContainsKey("format") && request.ResponseFormat is { Length: > 0 } output)
            Set(options, "format", output.ToLowerInvariant() switch { "wave" => "wav", "mpeg" => "mp3", "opus" => "ogg", var value => value });
        if (streaming) options.TryAdd("stream", JsonSerializer.SerializeToElement(true));
        Set(options, "text", request.Input);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var upstream = await SendAsync(client, HttpMethod.Post, "tts/v1/synthesize", JsonContent.Create(options), "Bearer", key, headers, ct);
        var format = upstream.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() switch
        {
            "audio/wav" => "wav", "audio/mp3" or "audio/mpeg" => "mp3", "audio/ogg" => "ogg",
            _ => throw new IOException("Khaya did not return WAV, MP3 or OGG audio.")
        };
        if (upstream.Content.Headers.ContentLength == 0) throw new IOException("Khaya returned empty audio.");
        return HttpSpeechAudio.Take(upstream, Id, HttpSpeechAudio.Headers(upstream, key, Cost), format);
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Select a Khaya transcription model.", 422);
        var fields = Read(Id, options, AsrReserved, legacyMetadata: true);
        if (model.Contains('/')) Set(fields, "language", model[(model.IndexOf('/') + 1)..]);
        else DefaultText(fields, "language", language);
        if (!fields.TryGetValue("language", out var lang) || lang.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(lang.GetString()))
            throw new ProviderRequestException("Khaya transcription requires a language.", 422);
        var query = string.Join('&', fields.Where(field => field.Value.ValueKind is not JsonValueKind.Null)
            .Select(field => $"{Uri.EscapeDataString(field.Key)}={Uri.EscapeDataString(field.Value.ValueKind == JsonValueKind.String ? field.Value.GetString()! : field.Value.GetRawText())}"));
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var content = new StreamContent(audio);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(mediaType);
        using var response = await SendAsync(client, HttpMethod.Post, "asr/v1/transcribe?" + query, content, "Bearer", key, headers, ct);
        var raw = SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key);
        var timings = Property(raw, "timings");
        var segments = Array(Property(timings, "words")).Concat(Array(Property(timings, "segments")))
            .Select(item => (Text: String(item, "text") ?? String(item, "word"), Start: Number(item, "start"), End: Number(item, "end")))
            .Where(item => item.Text is not null && item.Start is >= 0 && item.End >= item.Start && item.End > 0)
            .Select(item => new TranscriptionSegment { Text = item.Text!, StartSecond = item.Start!.Value, EndSecond = item.End!.Value }).ToArray();
        var responseHeaders = HttpSpeechAudio.Headers(response, key, Cost);
        return new() { Text = String(raw, "text") ?? throw new JsonException("Khaya returned no transcript."), Language = lang.GetString(), Segments = segments,
            ProviderMetadata = HttpFileTranscription.Metadata(Id, raw, responseHeaders),
            Response = new() { Timestamp = DateTime.UtcNow, ModelId = model, Body = raw, Headers = responseHeaders } };
    }

    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct) => HttpFileTranscription.StreamAsync(this, request, headers, ct);

    public async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        NativeTextTask.Validate(request);
        if (request.Messages.Any(message => message.ToolCalls?.Any() == true || message.ToolCallId is not null)
            || request.ToolChoiceOption is ChatCompletionNamedToolChoice || request.ToolChoice is not (null or "none"))
            throw new ProviderRequestException("Khaya translation does not support tools.", 422);
        if (!HasPrefix(request.Model, Translation, 2)) throw new ProviderRequestException("Select a Khaya translation model.", 422);
        var text = NativeTextTask.Text(request.Messages.LastOrDefault(message => message.Role == "user")?.Content
            ?? throw new ProviderRequestException("Khaya translation requires user text."));
        CheckText(text);
        var options = Read(Id, request.AdditionalProperties, TranslationReserved, legacyMetadata: true);
        if (request.Model.Contains('/'))
        {
            var pair = request.Model[(Translation.Length + 1)..].Split('-');
            if (pair is not [var source, var target] || !ValidSegment(source) || !ValidSegment(target))
                throw new ProviderRequestException("Select a Khaya source–target pair.", 422);
            if (options.ContainsKey("lang")) Set(options, "lang", $"{source}-{target}");
            else { Set(options, "source_language", source); Set(options, "target_language", target); }
        }
        var legacy = options.ContainsKey("lang");
        if (legacy && (options.ContainsKey("source_language") || options.ContainsKey("target_language")))
            throw new ProviderRequestException("Do not mix Khaya translation request formats.", 422);
        Set(options, legacy ? "in" : "text", text);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var upstream = await SendAsync(client, HttpMethod.Post, "translate/v1/translate", JsonContent.Create(options), "Bearer", key, headers, ct);
        var raw = SafeResult(await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct), key);
        var translated = raw.ValueKind == JsonValueKind.String ? raw.GetString() : String(raw, "text");
        return NativeTextTask.Result(request.Model, Id, translated ?? throw new JsonException("Khaya returned no translation."),
            new { body = raw, headers = HttpSpeechAudio.Headers(upstream, key, Cost) });
    }

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        yield return NativeTextTask.Completed(await CompleteChatAsync(request, headers, ct));
    }

    private static void CheckText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new ProviderRequestException("Khaya requires nonempty text.");
        if (text.Normalize(NormalizationForm.FormC).EnumerateRunes().Count() > 50_000)
            throw new ProviderRequestException("Khaya accepts up to 50,000 Unicode characters.", 422);
    }

    private static bool ValidSegment(string value) => value.Length is > 0 and <= 80 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
    private static bool HasPrefix(string model, string prefix, int count) => model.Split('/') is var parts && parts.Length <= count && parts[0] == prefix && parts.All(ValidSegment);
    private static double? Number(JsonElement item, string name) => Property(item, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out var number) ? number : null;
    private static void DefaultText(Dictionary<string, JsonElement> fields, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)) fields.TryAdd(name, JsonSerializer.SerializeToElement(value));
    }
}
