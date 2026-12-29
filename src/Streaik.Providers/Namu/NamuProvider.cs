using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class NamuProviderRegistration
{
    public static IServiceCollection AddNamu(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, NamuProvider.Id, "https://api.namuai-lab.com/v1/");
        return services.AddProvider<NamuProvider>(NamuProvider.Id);
    }
}

internal sealed class NamuProvider(IHttpClientFactory clients, IProviderCredentials credentials) : IModelListingProvider,
    IChatCompletionsProvider, INativeChatOptionsProvider, IChatAudioRoutingProvider, ISpeechProvider, ITranscriptionProvider
{
    internal const string Id = "namu";
    private const string Speech = "speech-synthesis", Recognition = "speech-recognition", Translation = "translation", VoicePrefix = Speech + "/";
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase) { "model", "input", "text", "file", "audio" };
    internal Action<object>? NativeUsageObserver { get; set; }
    public bool UsesScopedChatOptions => true;
    public bool IsSpeechModel(string model) => model == Speech || model.StartsWith(VoicePrefix, StringComparison.Ordinal)
        && NativeOcrJob.IsPathSegment(model[VoicePrefix.Length..]);
    public bool IsTranscriptionModel(string model) => model == Recognition;

    private static async Task<JsonElement[]> DiscoverAsync(HttpClient client, string path, CancellationToken ct)
    {
        var body = await NativeHttp.GetAsync<JsonElement>(client, path, static _ => { }, ct);
        return Property(body, "data") is { ValueKind: JsonValueKind.Array } data ? data.EnumerateArray().ToArray()
            : throw new JsonException($"Missing Namu {path} list.");
    }

    private static string Languages(JsonElement item) => string.Join(", ", MediaHttp.Array(Property(item, "languages"))
        .Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString()));

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in await DiscoverAsync(client, "models", ct))
        {
            var id = String(item, "id");
            if (id is not (Speech or Recognition or Translation) || String(item, "status") == "research" || !seen.Add(id)) continue;
            yield return new() { Id = id, OwnedBy = "Namu AI", Description = Languages(item),
                Name = id switch { Recognition => "Speech Recognition", Speech => "Speech Synthesis", _ => "Translation" },
                Type = id switch { Speech => "speech", Recognition => "transcription", _ => "language" }, Tags = id == Translation ? ["translate"] : null };
            if (id == Translation)
                yield return new() { Id = id, Name = "Audio Translation", OwnedBy = "Namu AI", Type = "transcription", Tags = ["translate"], Description = Languages(item) };
        }
        if (!seen.Contains(Speech)) yield break;
        foreach (var voice in await DiscoverAsync(client, "voices", ct))
        {
            if (String(voice, "id") is not { } id || !NativeOcrJob.IsPathSegment(id) || !seen.Add(VoicePrefix + id)) continue;
            var primary = String(voice, "language");
            yield return new() { Id = VoicePrefix + id, Name = primary is null ? id : $"{id} ({primary})", Type = "speech", OwnedBy = "Namu AI",
                Tags = ["voice"], Description = $"{String(voice, "description")} Languages: {Languages(voice)}".Trim() };
        }
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("Unknown Namu speech model.", 422);
        var options = Read(Id, request.AdditionalProperties, Controls, legacyMetadata: true);
        var voice = request.Model == Speech ? request.Voice ?? StringOption(options, "voice") : request.Model[VoicePrefix.Length..];
        if (string.IsNullOrWhiteSpace(voice)) throw new ProviderRequestException("Namu requires a voice.", 422);
        var format = StringOption(options, "format") ?? request.ResponseFormat ?? StringOption(options, "response_format") ?? "wav";
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var language = StringOption(options, "language");
        if (string.IsNullOrWhiteSpace(language))
        {
            var selected = (await DiscoverAsync(client, "voices", ct)).FirstOrDefault(v => String(v, "id") == voice);
            language = String(selected, "language") ?? throw new ProviderRequestException("Specify a language for the Namu voice.", 422);
        }
        var payload = new { text = request.Input, voice, language, format };
        using var message = NativeHttp.Post("speech", payload, NativeHttp.Bearer(key), headers, Json, format == "json" ? "application/json" : "audio/*");
        using var response = await NativeHttp.SendAsync(client, message, ct);
        var safeHeaders = HttpSpeechAudio.Headers(response, key, "X-Audio-Seconds");
        if (format == "json")
        {
            var body = SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key);
            if (Property(body, "audio") is not { ValueKind: JsonValueKind.String } audio || !audio.TryGetBytesFromBase64(out var bytes) || bytes.Length == 0)
                throw new JsonException("Missing Namu WAV audio.");
            var metadata = body.EnumerateObject().Where(p => p.Name != "audio").ToDictionary(p => p.Name, p => p.Value);
            metadata["audioFormat"] = JsonSerializer.SerializeToElement("wav");
            var usage = HttpFileTranscription.Number(body, "audio_seconds") is >= 0 ? UsageCounts(body, "audio_seconds") : null;
            if (usage is { } measured) NativeUsageObserver?.Invoke(measured);
            return new SpeechProviderResponse(new ByteArrayContent(bytes) { Headers = { ContentType = new("audio/wav") } }, Metadata(Id, metadata))
                { Usage = usage, ResponseHeaders = safeHeaders, RequestBody = payload, ResponseBody = metadata };
        }
        if (safeHeaders.TryGetValue("X-Audio-Seconds", out var header) && decimal.TryParse(header, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds >= 0)
            NativeUsageObserver?.Invoke(new { audio_seconds = seconds });
        if (response.Content.Headers.ContentType?.MediaType is null or "application/octet-stream")
            response.Content.Headers.ContentType = new(format switch { "mp3" => "audio/mpeg", "opus" or "ogg" => "audio/ogg", "wav" => "audio/wav",
                _ => throw new JsonException("Missing Namu audio media type.") });
        return HttpSpeechAudio.Take(response, Id, safeHeaders, format);
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (model is not (Recognition or Translation)) throw new ProviderRequestException("Unknown Namu transcription model.", 422);
        var fields = Read(Id, options, Controls);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var form = new MultipartFormDataContent();
        AddFile(form, "file", audio, mediaType, fileName);
        if (model == Translation) AddFields(form, TranslationFields(fields));
        else if ((string.IsNullOrWhiteSpace(language) ? StringOption(fields, "language") : language) is { Length: > 0 } code)
            form.Add(new StringContent(code), "language");
        using var upstream = await SendAsync(client, HttpMethod.Post, model == Translation ? "translate" : "transcribe", form, "Bearer", key, headers, ct);
        var result = await HttpFileTranscription.ReadTextAsync(upstream, Id, model, key, "audio_seconds", ct);
        if (model == Translation && result.Response.Body is JsonElement raw) result.Usage = TranslationUsage(raw, textInput: false);
        if (result.Usage is { } usage) NativeUsageObserver?.Invoke(usage);
        return result;
    }

    private static JsonObject TranslationFields(Dictionary<string, JsonElement> options)
    {
        var source = StringOption(options, "source");
        var target = StringOption(options, "target");
        if ((source, target) is not (("ha", "fr") or ("fr", "ha")))
            throw new ProviderRequestException("Namu translation requires source and target ha/fr or fr/ha.", 422);
        var fields = new JsonObject { ["source"] = source, ["target"] = target };
        if (options.TryGetValue("include_audio", out var include))
            fields["include_audio"] = bool.TryParse(include.ToString(), out var flag) ? flag : throw new ProviderRequestException("include_audio must be boolean.");
        return fields;
    }

    private static JsonElement? TranslationUsage(JsonElement body, bool textInput)
    {
        var usage = new JsonObject();
        if (Property(body, "characters") is { ValueKind: JsonValueKind.Number } count && count.TryGetInt64(out var characters) && characters >= 0)
        {
            usage["characters"] = characters;
            if (textInput) usage["metered_seconds"] = characters / 15m;
        }
        if (HttpFileTranscription.Number(body, "audio_seconds") is >= 0 and { } seconds) usage["audio_seconds"] = seconds;
        return usage.Count > 0 ? JsonSerializer.SerializeToElement(usage) : null;
    }

    public async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Model != Translation) throw new ProviderRequestException("Unknown Namu language model.", 422);
        NativeTextTask.Validate(request);
        var options = NativeDocumentChat.Options(request, Id, ["file", "text", "audio"]);
        var input = NativeDocumentChat.LatestUser(request);
        var attachments = (input.Parts ?? []).Where(p => p is not ChatMessageTextPart).ToArray();
        if (attachments.Length > 0)
        {
            var audio = attachments switch
            {
                [ChatMessageInputAudioPart { InputAudio: var part }] => EmbeddedAttachment.FromBase64(part.Data, HttpFileTranscription.FileType(part.Format).Mime, "audio." + part.Format),
                [ChatMessageFilePart { File: { FileData: { } data, FileId: null } file }] => EmbeddedAttachment.FromDataUrl(data, file.Filename),
                _ => throw new ProviderRequestException("Namu translation accepts one inline audio file or text.", 422)
            };
            if (!audio.MediaType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
                throw new ProviderRequestException("Namu translation requires an audio file.", 422);
            using var stream = new MemoryStream(audio.Bytes, writable: false);
            var translated = await TranscribeAsync(Translation, stream, audio.MediaType, audio.Filename, null, options, headers, ct);
            return NativeTextTask.Result(Translation, Id, translated.Text, translated.ProviderMetadata![Id]);
        }
        var payload = TranslationFields(options);
        payload["text"] = NativeTextTask.Text(input);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var body = SafeResult(await NativeHttp.PostAsync<object, JsonElement>(client, "translate", payload, NativeHttp.Bearer(key), headers, Json, ct), key);
        var text = String(body, "text") ?? throw new JsonException("Missing Namu translation.");
        if (TranslationUsage(body, textInput: true) is { } usage) NativeUsageObserver?.Invoke(usage);
        return NativeTextTask.Result(Translation, Id, text, body);
    }

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        yield return NativeTextTask.Completed(await CompleteChatAsync(request, headers, ct));
    }
}
