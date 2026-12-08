using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Streaik.OpenAI.Models;

namespace Streaik.Providers;

internal sealed class DeepLRealtimeProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : RealtimeProvisioning(clients, credentials, "deepl"), IRealtimeTokenProvider, IModelListingProvider
{
    private const string TranslationPrefix = "voice-realtime/translate-to/";

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (!HasKey) yield break;
        var key = Key();
        yield return new() { Id = "voice-realtime", Name = "DeepL Voice — Transcription", Type = "transcription", Tags = ["real-time", "realtime-token"] };
        var host = key.EndsWith(":fx", StringComparison.OrdinalIgnoreCase) ? "api-free.deepl.com" : "api.deepl.com";
        var response = await SendJsonAsync(HttpMethod.Get, $"https://{host}/v3/languages?resource=voice", null,
            request => request.Headers.Authorization = new("DeepL-Auth-Key", key), ct, key);
        if (response is not JsonArray languages) throw new JsonException("Expected a DeepL language list.");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var language in languages.OfType<JsonObject>())
            if (language["usable_as_target"] is JsonValue supported && supported.TryGetValue<bool>(out var target) && target
                && Text(language, "lang") is { } tag && ValidTag(tag) && seen.Add(tag))
                yield return new() { Id = TranslationPrefix + tag, Name = "DeepL Voice — Translate to " + (Text(language, "name") ?? tag),
                    Type = "transcription", Tags = ["real-time", "realtime-token", "translate"] };
    }

    protected override async Task<Ticket> ProvisionAsync(string model, JsonObject options, bool generic, CancellationToken ct)
    {
        var target = model.StartsWith(TranslationPrefix, StringComparison.Ordinal) ? model[TranslationPrefix.Length..] : null;
        if (model != "voice-realtime" && (target is null || !ValidTag(target)))
            throw new ProviderRequestException("Select a DeepL Voice realtime transcription model.");
        options["source_media_content_type"] = "audio/pcm;encoding=s16le;rate=16000";
        options["message_format"] = "json";
        options["target_languages"] = target is null ? new JsonArray() : new JsonArray(target);
        foreach (var name in new[] { "target_media_languages", "target_media_content_type", "target_media_voice" }) options.Remove(name);
        var now = DateTimeOffset.UtcNow;
        var result = await PostAsync("v3/voice/realtime", options, ct, "DeepL-Auth-Key");
        var token = NeedText(result, "token");
        var url = SecureUrl(Text(result, "streaming_url"), domain: "deepl.com");
        result.Remove("token");
        return new(token, now.AddMinutes(1).ToUnixTimeSeconds(), url, result);
    }

    private static bool ValidTag(string tag) => tag.Length <= 64 && Regex.IsMatch(tag, "^[a-z]{2,3}(-[a-z0-9]{2,8})*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
}

internal sealed class NiaVoiceRealtimeProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : RealtimeProvisioning(clients, credentials, "niavoice"), IModelListingProvider
{
    private static readonly Dictionary<string, (string Path, string Type)> Routes = new(StringComparer.Ordinal)
    {
        ["nia-realtime-1"] = ("session", "audio"), ["nia-conversational-en"] = ("conversational", "audio"),
        ["nia-realtime-tts-1"] = ("tts", "audio"), ["nia-realtime-stt-1"] = ("stt", "transcription"),
        ["nia-live-stt-auto-1"] = ("stt/auto", "transcription"), ["nia-live-stt-lang-1"] = ("stt/lang", "transcription")
    };

    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct) => Models(Routes.Select(p => (p.Key, p.Value.Type)), ct);

    protected override async Task<Ticket> ProvisionAsync(string model, JsonObject options, bool generic, CancellationToken ct)
    {
        if (!Routes.TryGetValue(model, out var route)) throw new ProviderRequestException("Select a NiaVoice realtime model.");
        var now = DateTimeOffset.UtcNow;
        var result = await PostAsync($"v1/realtime/{route.Path}", options, ct);
        var token = NeedText(result, "token");
        var expiry = Expiry(result["expires_at"]) ?? Deadline(now, result["expires_in"])
            ?? throw new JsonException("NiaVoice omitted the realtime token lifetime.");
        result.Remove("token");
        return new(token, expiry, Metadata: result);
    }
}

internal sealed class SpeakAIRealtimeProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : RealtimeProvisioning(clients, credentials, "speakai"), IModelListingProvider
{
    private const string Host = "wss://listen.speakai.co";
    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct) => Models([("live-transcription", "transcription")], ct);

    protected override async Task<Ticket> ProvisionAsync(string model, JsonObject options, bool generic, CancellationToken ct)
    {
        if (model != "live-transcription") throw new ProviderRequestException("Select the SpeakAI live-transcription model.");
        var key = Key();
        var now = DateTimeOffset.UtcNow;
        var result = await SendAsync(HttpMethod.Post, "live-transcription/token", options,
            request => request.Headers.Add("x-speakai-key", key), ct, key);
        var data = result["data"] as JsonObject ?? result;
        var token = Text(data, "token") ?? Text(data, "accessToken") ?? NeedText(data, "jwt");
        var expiry = Deadline(now, data["expiresIn"] ?? data["expires_in"] ?? data["ttl"])
            ?? Expiry(data["expiresAt"] ?? data["expires_at"]) ?? JwtExpiry(token) ?? now.AddMinutes(5).ToUnixTimeSeconds();
        foreach (var name in new[] { "token", "accessToken", "jwt" }) { data.Remove(name); result.Remove(name); }
        result["connection"] = new JsonObject { ["url"] = Host, ["namespace"] = "/v1/live", ["protocol"] = "socket.io", ["tokenQueryParameter"] = "speak-api-key" };
        return new(token, expiry, Metadata: result);
    }

    // The JWT is used only as a client-side expiry hint, not for authentication or authorization.
    private static long? JwtExpiry(string token)
    {
        var parts = token.Split('.');
        if (parts.Length != 3) return null;
        var payload = parts[1].Replace('-', '+').Replace('_', '/');
        try { return Expiry(DecodeTicket(payload.PadRight((payload.Length + 3) / 4 * 4, '='))["exp"]); }
        catch (JsonException) { return null; }
    }
}

internal sealed class AgentPhoneRealtimeProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : RealtimeProvisioning(clients, credentials, "agentphone"), IModelListingProvider
{
    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (!HasKey) yield break;
        var key = Key();
        var result = await SendAsync(HttpMethod.Get, "v1/agents", null, request => request.Headers.Authorization = new("Bearer", key), ct, key);
        if (result["data"] is not JsonArray agents) yield break;
        foreach (var agent in agents.OfType<JsonObject>())
            if (Text(agent, "id") is { } id)
                yield return new() { Id = id, Name = Text(agent, "name") ?? id, Description = Text(agent, "description"),
                    Object = "model", OwnedBy = "agentphone", Type = "audio", Tags = ["real-time", "realtime-token", "agent"] };
    }

    protected override async Task<Ticket> ProvisionAsync(string model, JsonObject options, bool generic, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var result = await PostAsync("v1/calls/web", new() { ["agentId"] = model }, ct);
        var token = NeedText(result, "accessToken");
        result.Remove("accessToken");
        return new(token, now.AddSeconds(30).ToUnixTimeSeconds(), Metadata: result.Count == 0 ? null : result);
    }
}

internal sealed class OpperAIRealtimeProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : RealtimeProvisioning(clients, credentials, "opperai"), IRealtimeTokenProvider, IModelListingProvider
{
    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (!HasKey) yield break;
        var key = Key();
        var response = await SendAsync(HttpMethod.Get, "v3/audio/models", null, request => request.Headers.Authorization = new("Bearer", key), ct, key);
        if (response["models"] is not JsonArray models) yield break;
        foreach (var model in models.OfType<JsonObject>())
            if (Text(model, "id") is { } id && (id.Contains("realtime", StringComparison.OrdinalIgnoreCase)
                || Text(model, "type") is { } type && type.Contains("realtime", StringComparison.OrdinalIgnoreCase)))
                yield return new() { Id = id, Name = Text(model, "name") ?? id, OwnedBy = Text(model, "provider_display_name") ?? "opperai",
                    Type = TranscriptionOnly(model) ? "transcription" : "audio", Tags = ["realtime", "realtime-token"] };
    }

    private static bool TranscriptionOnly(JsonObject model) => model["output_modalities"] is JsonArray outputs && outputs.Count > 0
        && outputs.All(modality => modality is JsonValue value && value.TryGetValue<string>(out var name) && name == "text");

    protected override async Task<Ticket> ProvisionAsync(string model, JsonObject options, bool generic, CancellationToken ct)
    {
        var payload = new JsonObject();
        var config = new JsonObject();
        foreach (var (name, field) in options)
        {
            if (name.Equals("config", StringComparison.OrdinalIgnoreCase))
                config = field?.DeepClone() as JsonObject ?? throw new ProviderRequestException("OpperAI config must be an object.");
            else if (name.Equals("locked_fields", StringComparison.OrdinalIgnoreCase) || name.Equals("ttl_seconds", StringComparison.OrdinalIgnoreCase))
                payload[name.ToLowerInvariant()] = field?.DeepClone();
        }
        if (!config.ContainsKey("model")) config["model"] = model;
        payload["config"] = config;
        var result = await PostAsync("v3/realtime-sessions", payload, ct);
        var token = NeedText(result, "client_secret");
        var expiry = Expiry(result["expires_at"]) ?? throw new JsonException("OpperAI omitted the realtime token expiry.");
        var url = Text(result, "ws_url");
        if (url is not null || generic) url = SecureUrl(url);
        result.Remove("client_secret");
        return new(token, expiry, url, new() { ["ws_url"] = url, ["response"] = result });
    }
}

internal sealed class PalabraAIRealtimeProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : RealtimeProvisioning(clients, credentials, "palabraai"), IRealtimeTokenProvider, IModelListingProvider
{
    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct) => Models([("s2s", "audio"), ("stt", "transcription"), ("tts", "speech")], ct);

    protected override async Task<Ticket> ProvisionAsync(string model, JsonObject options, bool generic, CancellationToken ct)
    {
        var intent = options.ContainsKey("intent") ? Option(options, "intent") : model.ToLowerInvariant() switch
        {
            "s2s" or "speech-to-speech" or "translation" => "s2s", "stt" or "speech-to-text" or "transcription" => "stt",
            "tts" or "text-to-speech" => "tts", _ => throw new ProviderRequestException("Select s2s, stt, or tts for PalabraAI realtime.")
        };
        if (intent is not ("s2s" or "stt" or "tts")) throw new ProviderRequestException("Invalid PalabraAI intent.");
        options["intent"] = intent;
        var transport = options.ContainsKey("connection_type") ? Option(options, "connection_type") : "ws";
        if (transport is not ("ws" or "webrtc") || transport == "webrtc" && intent != "s2s")
            throw new ProviderRequestException("PalabraAI WebRTC is available only for speech-to-speech.");
        if (generic && transport == "webrtc") throw new ProviderRequestException("Use /v1/realtime/client_secrets for PalabraAI WebRTC connection data.");
        var now = DateTimeOffset.UtcNow;
        var result = await PostAsync("session-storage/v2/sessions", options, ct);
        var data = result["data"] as JsonObject ?? throw new JsonException("PalabraAI omitted session data.");
        var token = NeedText(data, "token");
        data.Remove("token");
        intent = Text(data, "intent") ?? intent;
        transport = Text(data, "connection_type") ?? transport;
        string? url = null;
        if (transport == "ws")
        {
            url = intent switch
            {
                "s2s" => $"wss://streaming.palabra.ai/streaming-api/{Guid.NewGuid():N}/v1/speech-to-speech/stream",
                "stt" => "wss://stream.palabra.ai/asr/v1/speech-to-text/stream",
                "tts" => "wss://stream.palabra.ai/tts-api/v1/text-to-speech/stream",
                _ => throw new JsonException("PalabraAI returned an unsupported intent.")
            };
            data["ws_url"] = url;
            data["token_parameter"] = "token";
        }
        return new(token, Expiry(data["connect_by"]) ?? Deadline(now, options["expires_in_seconds"]) ?? now.AddHours(1).ToUnixTimeSeconds(),
            url, (JsonObject)data.DeepClone());
    }
}
