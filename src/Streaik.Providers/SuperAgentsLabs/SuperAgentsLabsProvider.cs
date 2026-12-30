using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class SuperAgentsLabsRegistration
{
    public static IServiceCollection AddSuperAgentsLabs(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SuperAgentsLabsProvider.Id, "https://api.superagentslabs.co/v1/");
        return services.AddProvider<SuperAgentsLabsProvider>(SuperAgentsLabsProvider.Id);
    }
}

internal sealed class SuperAgentsLabsProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IStreamingSpeechProvider, ITranscriptionProvider, IStreamingTranscriptionProvider,
      IChatAudioRoutingProvider, IRealtimeTokenProvider
{
    internal const string Id = "superagentslabs";
    private const string Socket = "wss://api.superagentslabs.co/v1/convai/conversation";
    private const string Dialogue = "text-to-dialogue";
    internal static bool IsDialogue(string model) => model.EndsWith("/" + Dialogue, StringComparison.Ordinal);
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
        { "input", "text", "model", "model_id", "file", "url", "source_url", "cloud_storage_url", "endpoint", "xi-api-key", "token",
          "stream", "stream_format", "webhook", "webhook_id", "response_format" };

    public bool IsTranscriptionModel(string model) => model is "scribe_v1" or "scribe_v2" or "whisper-1" || model.StartsWith("stt/", StringComparison.Ordinal);
    public bool IsSpeechModel(string model) => !IsTranscriptionModel(model) && !model.StartsWith("agents/", StringComparison.Ordinal)
        && !model.Split('/', 2)[0].Contains("realtime", StringComparison.OrdinalIgnoreCase);

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var key = credentials.GetApiKey(Id);
        if (string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var auth = NativeHttp.Bearer(key);
        var models = await NativeHttp.GetAsync<JsonElement>(client, "models", auth, ct);
        var pricing = await NativeHttp.GetAsync<JsonElement>(client, "pricing", auth, ct);
        var voices = await NativeHttp.GetAsync<JsonElement>(client, "voices", auth, ct);
        var voiceModels = Array(Property(pricing, "voces")).Where(v => String(v, "model_id") != null)
            .ToLookup(v => String(v, "voice_id"), v => String(v, "model_id"));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in Array(models))
        {
            if (String(row, "model_id") is not { } model || !NativeVideoMedia.ValidId(model) || !IsSpeechModel(model)
                || Property(row, "can_do_text_to_speech").ValueKind == JsonValueKind.False || !seen.Add(model)) continue;
            var name = String(row, "name") ?? model;
            yield return new() { Id = model, Name = name, Type = "speech", OwnedBy = Id, Description = String(row, "description") };
            yield return new() { Id = $"{model}/{Dialogue}", Name = name + " Dialogue", Type = "speech", OwnedBy = Id };
            foreach (var v in Array(Property(voices, "voices")))
            {
                if (String(v, "voice_id") is not { } voice || !NativeVideoMedia.ValidId(voice) || voice == Dialogue
                    || voiceModels.Contains(voice) && !voiceModels[voice].Contains(model) || !seen.Add($"{model}/{voice}")) continue;
                yield return new() { Id = $"{model}/{voice}", Name = $"{name} · {String(v, "name") ?? voice}", Type = "speech",
                    Tags = ["voice"], Description = String(v, "category"), OwnedBy = Id };
            }
        }
        // The pricing API lists STT engines separately. Do not list aliases (including realtime aliases) as engines.
        foreach (var row in Array(Property(pricing, "stt")))
            if (String(row, "model_id") is { } model && NativeVideoMedia.ValidId(model) && !model.Contains("realtime", StringComparison.OrdinalIgnoreCase)
                && seen.Add("stt/" + model))
                yield return new() { Id = "stt/" + model, Name = String(row, "nombre") ?? model, Type = "transcription", OwnedBy = Id };

        var cursors = new HashSet<string>();
        var path = "convai/agents?page_size=100";
        for (var n = 0; n < 100; n++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            auth(request.Headers);
            using var response = await client.SendAsync(request, ct);
            if (response.StatusCode == System.Net.HttpStatusCode.Forbidden) yield break; // speech-only key
            await NativeHttp.EnsureSuccessAsync(response, request, client.DefaultRequestHeaders, ct);
            var page = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
            foreach (var row in Array(Property(page, "agents")))
                if (String(row, "agent_id") is { } agent && ValidAgent(agent) && seen.Add("agents/" + agent))
                    yield return new() { Id = "agents/" + agent, Name = String(row, "name") ?? agent, Type = "audio", Tags = ["realtime", "agent"], OwnedBy = Id };
            if (Property(page, "has_more").ValueKind != JsonValueKind.True || String(page, "next_cursor") is not { Length: > 0 } cursor || !cursors.Add(cursor)) break;
            path = "convai/agents?page_size=100&cursor=" + Uri.EscapeDataString(cursor);
        }
    }

    private static bool ValidAgent(string id) => id.Length is > 0 and <= 256 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    public async Task<RealtimeTokenResponse> CreateRealtimeTokenAsync(string model, RealtimeTokenRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        RealtimeOptions.ValidateNativeConfig(request.SessionConfig);
        if (!model.StartsWith("agents/", StringComparison.Ordinal) || !ValidAgent(model[7..]) || RealtimeOptions.Read(request, Id).Count != 0)
            throw new ProviderRequestException("Select a Super Agents Labs voice agent.");
        var agent = model[7..];
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var expiry = DateTimeOffset.UtcNow.AddMinutes(15);
        using var message = new HttpRequestMessage(HttpMethod.Get, "convai/conversation/get-signed-url?agent_id=" + agent);
        message.Headers.Authorization = new("Bearer", key);
        using var response = await NativeHttp.SendAsync(client, message, ct, errorText: _ => "Voice agent authorization failed.");
        var result = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var signed = RealtimeOptions.Required(result, "signed_url", key);
        if (!signed.StartsWith(Socket + "?", StringComparison.Ordinal) || signed.Length > 4096 || signed.Contains('#') || signed.Any(c => c is < '!' or > '~')
            || Uri.UnescapeDataString(signed).Contains(key, StringComparison.Ordinal)) throw InvalidTicket();
        var query = QueryHelpers.ParseQuery(signed[Socket.Length..]);
        if (!query.TryGetValue("agent_id", out var selected) || selected.ToString() != agent || !query.Any(x => x.Key != "agent_id" && !string.IsNullOrWhiteSpace(x.Value))
            || query.Keys.Any(k => k.Replace("-", "").Replace("_", "").ToLowerInvariant() is "apikey" or "xiapikey" or "authorization" or "key")) throw InvalidTicket();
        // The complete URL is the credential. Never parse and re-encode its signature.
        return new() { Url = Socket, Token = signed, ExpiresAt = expiry.ToUnixTimeSeconds() };
        static JsonException InvalidTicket() => new("Invalid voice agent credential.");
    }

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => Speech(request, headers, false, ct);
    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => Speech(request, headers, true, ct);

    internal static void AddDialogueInputs(StreamingSpeechRequest request, Dictionary<string, JsonElement> options)
    {
        if (options.ContainsKey("inputs") || options.ContainsKey("script")) return;
        var inputs = new JsonArray();
        foreach (var part in request.Text)
        {
            var input = ToObject(NativeMediaOptions.ReadScoped(Id, part.ProviderOptions, Reserved));
            input["voice_id"] = part.Voice ?? request.Voice;
            input["text"] = part.Text;
            inputs.Add(input);
        }
        NativeMediaOptions.Set(options, "inputs", inputs);
    }

    private async Task<HttpResponseMessage> Speech(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, bool stream, CancellationToken ct)
    {
        var fields = ToObject(NativeMediaOptions.Read(Id, request.AdditionalProperties, Reserved));
        var parts = request.Model.Split('/', 2);
        if (!IsSpeechModel(request.Model) || !NativeVideoMedia.ValidId(parts[0])) throw new ProviderRequestException("Invalid speech model.");
        var preset = parts.ElementAtOrDefault(1);
        var dialogue = preset == Dialogue || fields.ContainsKey("inputs") || fields.ContainsKey("script");
        var format = fields["output_format"]?.ToString() ?? request.ResponseFormat switch
        {
            null or "mp3" => "mp3_44100_128", "pcm" => "pcm_24000", "wav" => "wav_24000", var native => native
        };
        fields.Remove("output_format");
        fields["model_id"] = parts[0];
        var voice = request.Voice ?? fields["voice_id"]?.ToString() ?? fields["voice"]?.ToString();
        fields.Remove("voice_id");
        fields.Remove("voice");
        var path = "text-to-dialogue";
        var query = new Dictionary<string, string?> { ["output_format"] = format };
        if (dialogue)
        {
            if (preset is not (null or Dialogue)) throw new ProviderRequestException("Use a dialogue model rather than a voice preset.");
            if (fields["inputs"] is JsonArray { Count: > 0 } inputs)
            {
                if (inputs.Any(x => x is not JsonObject || x["text"] is not JsonValue text || !text.TryGetValue<string>(out var line) || string.IsNullOrWhiteSpace(line)
                    || x["voice_id"] is not JsonValue value || !value.TryGetValue<string>(out var id) || !NativeVideoMedia.ValidId(id)))
                    throw new ProviderRequestException("Dialogue inputs need text and voice_id.");
            }
            else if (string.IsNullOrWhiteSpace(fields["script"]?.ToString())) throw new ProviderRequestException("Provide inputs or a script for dialogue.");
        }
        else
        {
            if (preset != null && voice != null && voice != preset) throw new ProviderRequestException("Conflicting voice selection.");
            voice ??= preset;
            if (!NativeVideoMedia.ValidId(voice) || string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("Speech needs a voice and text.");
            path = "text-to-speech/" + Uri.EscapeDataString(voice!);
            fields["text"] = request.Input;
            if (fields.Remove("language", out var language)) fields["language_code"] ??= language;
            if (request.Speed is { } speed)
            {
                fields["voice_settings"] ??= new JsonObject();
                if (fields["voice_settings"] is not JsonObject) throw new ProviderRequestException("Expected a voice_settings object.");
                fields["voice_settings"]!["speed"] = speed;
            }
            foreach (var name in new[] { "enable_logging", "optimize_streaming_latency" })
                if (fields.Remove(name, out var value)) query[name] = value?.ToString();
        }
        using var client = clients.CreateClient(Id);
        using var upstream = await SendAsync(client, HttpMethod.Post, QueryHelpers.AddQueryString(path + (stream ? "/stream" : ""), query),
            JsonContent.Create(fields), "Bearer", RequiredKey(credentials, Id), headers, ct);
        if (upstream.Content.Headers.ContentType?.MediaType is null or "application/octet-stream")
            upstream.Content.Headers.ContentType = new(format.Split('_')[0] switch { "pcm" => "audio/pcm", "wav" => "audio/wav", _ => "audio/mpeg" });
        return SpeechProviderResponse.TakeAudio(upstream, fields);
    }

    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct) => HttpFileTranscription.StreamAsync(this, request, headers, ct);

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var native = model.StartsWith("stt/", StringComparison.Ordinal) ? model[4..] : model;
        if (!NativeVideoMedia.ValidId(native) || native.Contains("realtime", StringComparison.OrdinalIgnoreCase)) throw new ProviderRequestException("Select a file transcription model.");
        var key = RequiredKey(credentials, Id);
        var fields = ToObject(NativeMediaOptions.Read(Id, options, Reserved));
        fields["model_id"] = native;
        language ??= fields["language"]?.ToString();
        fields.Remove("language");
        if (!string.IsNullOrWhiteSpace(language)) fields["language_code"] = language;
        foreach (var name in new[] { "timestamp_granularities", "timestamp_granularities[]" })
            if (fields.Remove(name, out var value) && value?.ToString().Contains("word", StringComparison.Ordinal) == true) fields["timestamps_granularity"] ??= "word";
        using var client = clients.CreateClient(Id);
        using var form = new MultipartFormDataContent();
        AddFile(form, "file", audio, mediaType, fileName);
        AddFields(form, fields);
        using var response = await SendAsync(client, HttpMethod.Post, "speech-to-text", form, "Bearer", key, headers, ct);
        var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        return HttpFileTranscription.TimedTranscript(body, Id, model, key, "audio_duration_secs", response);
    }
}
