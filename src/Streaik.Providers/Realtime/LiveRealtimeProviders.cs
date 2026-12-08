using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.OpenAI.Model.Providers.OpenAI.Live;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;

namespace Streaik.Providers;

internal sealed class XpectrumRealtimeProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : RealtimeProvisioning(clients, credentials, "xpectrum"), IRealtimeTokenProvider, IModelListingProvider
{
    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (!HasKey) yield break;
        var key = Key();
        var result = await SendAsync(HttpMethod.Get, "models", null, request => request.Headers.Authorization = new("Bearer", key), ct, key);
        if (result["data"] is not JsonArray models) yield break;
        foreach (var item in models.OfType<JsonObject>())
            if (Text(item, "id") is { } id)
                yield return new() { Id = id, Name = Text(item, "name") ?? Text(item, "title") ?? id, Description = Text(item, "description"),
                    Object = "model", OwnedBy = Text(item, "owned_by") ?? "xpectrum", Type = "audio", Tags = ["real-time", "realtime-token", "agent"] };
    }

    protected override async Task<Ticket> ProvisionAsync(string model, JsonObject options, bool generic, CancellationToken ct)
    {
        var key = Key();
        var now = DateTimeOffset.UtcNow;
        var result = await SendAsync(HttpMethod.Post, "voice/tokens/generate", options.Count == 0 ? null : options, request =>
        {
            request.Headers.Authorization = new("Bearer", key);
            request.Headers.Add("x-api-key", key);
        }, ct, key);
        var token = NeedText(result, "token");
        var url = SecureUrl(Text(result, "livekit_url"), allowHttps: true);
        return new(token, Deadline(now, result["expires_in"]), url, result);
    }
}

internal sealed class NapsterRealtimeProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : RealtimeProvisioning(clients, credentials, "napster"), IOpenAILiveSessionProvider, IModelListingProvider
{
    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct) => Models([("agent", "audio"), ("companion", "audio")], ct);

    protected override async Task<Ticket> ProvisionAsync(string model, JsonObject options, bool generic, CancellationToken ct)
    {
        var (native, details, expiry) = await ConnectAsync(model, options, ct);
        return new(NeedText(native, "token"), expiry, Metadata: new() { ["response"] = native, ["connectionDetails"] = details });
    }

    public async Task<LiveSessionResponse> CreateLiveSessionAsync(LiveSessionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Transport is not LiveAdditionalRequestTransport { Type: "napster" } transport || transport.AdditionalProperties is { Count: > 0 })
            throw new ProviderRequestException("Napster uses the napster transport; supply native connection options in session extension data.");
        var config = request.Session;
        if (config.Audio is not null || config.Instructions is not null || config.Client is not null || config.Delegation is not null
            || config.Input is not null || config.Store == true || config.Triggers is not null)
            throw new ProviderRequestException("Napster inherits agent settings; use native connection options in session extension data.");
        var options = config.AdditionalProperties is { } nativeOptions ? MediaHttp.ToObject(nativeOptions) : new();
        var (native, details, _) = await ConnectAsync(config.Model, options, ct);
        return new()
        {
            Session = new() { Id = NeedText(native["connection"] as JsonObject, "id") },
            Transport = new LiveAdditionalResponseTransport("napster")
            {
                AdditionalProperties = new()
                {
                    ["response"] = JsonSerializer.SerializeToElement(native),
                    ["connectionDetails"] = JsonSerializer.SerializeToElement(details)
                }
            }
        };
    }

    private async Task<(JsonObject Native, JsonObject Details, long Expiry)> ConnectAsync(string model, JsonObject options, CancellationToken ct)
    {
        string path;
        var channel = "webrtc";
        if (model == "agent")
        {
            var agent = Option(options, "agentId");
            if (agent is "." or "..") throw new ProviderRequestException("Invalid Napster agent ID.");
            options.Remove("agentId");
            if (options.ContainsKey("companionId") || options.ContainsKey("providerConfig"))
                throw new ProviderRequestException("Napster agents inherit companion and provider configuration.");
            channel = Option(options, "channelType");
            if (channel == "kiosk") throw new ProviderRequestException("Napster kiosk connections require a paired Napster Station.");
            if (channel is not ("webrtc" or "websocket")) throw new ProviderRequestException("Napster channelType must be webrtc or websocket.");
            if (options.ContainsKey("modality"))
            {
                var mode = Option(options, "modality");
                if (mode is not ("audio" or "text" or "video") || mode == "text" && channel != "websocket" || mode == "video" && channel == "websocket")
                    throw new ProviderRequestException("The Napster modality is not valid for the selected channel.");
            }
            path = $"public/agents/{Uri.EscapeDataString(agent)}/connections";
        }
        else if (model == "companion")
        {
            _ = Option(options, "companionId");
            if (options["providerConfig"] is not JsonObject || options.ContainsKey("agentId") || options.ContainsKey("channelType") || options.ContainsKey("modality"))
                throw new ProviderRequestException("Napster companions require a providerConfig object and use WebRTC.");
            path = "public/connections";
        }
        else throw new ProviderRequestException("Select the Napster agent or companion model.");

        var version = options.ContainsKey("apiVersion") ? Option(options, "apiVersion") : null;
        if (version?.Any(char.IsControl) == true) throw new ProviderRequestException("Invalid Napster API version.");
        options.Remove("apiVersion");
        var key = Key();
        var native = await SendAsync(HttpMethod.Post, path, options, message =>
        {
            message.Headers.Add("X-Api-Key", key);
            if (version is not null) message.Headers.Add("X-API-Version", version);
        }, ct, key);
        _ = NeedText(native["connection"] as JsonObject, "id");
        var details = DecodeTicket(NeedText(native, "token"));
        CheckCredentials(details, key);
        var expiry = Expiry(details["expiresAt"]);
        if (expiry is null || expiry <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            throw new JsonException("Napster returned an invalid or expired connection deadline.");
        if (channel == "websocket") _ = SecureUrl(Text(details, "url"), allowHttps: true);
        else
        {
            var rtc = details["connection"] as JsonObject;
            _ = NeedText(rtc, "id");
            _ = SecureUrl(Text(rtc, "signalingEndpoint"), allowHttps: true);
        }
        return (native, details, expiry.Value);
    }
}

internal sealed class InworldRealtimeProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : RealtimeProvisioning(clients, credentials, "inworld"), IRealtimeTokenProvider, IRealtimeSessionProvider, IModelListingProvider
{
    private const string Host = "api.inworld.ai";
    private const string Socket = "wss://api.inworld.ai/api/v1/realtime/session";

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (!HasKey) yield break;
        var key = Key();
        var result = await SendAsync(HttpMethod.Get, "llm/v1alpha/models", null, req => req.Headers.Authorization = new("Basic", key), ct, key);
        if (result["models"] is not JsonArray models) yield break;
        foreach (var model in models.OfType<JsonObject>())
            if (Text(model, "model") is { } id && Text(model, "provider") is { } provider && IsRealtimeModel(id))
                yield return new() { Id = $"{provider}/{id}", Name = id, Object = "model", OwnedBy = Text(model, "modelCreator") ?? "inworld",
                    Type = "audio", Tags = ["real-time", "realtime-token", "webrtc"] };
    }

    protected override async Task<Ticket> ProvisionAsync(string model, JsonObject options, bool generic, CancellationToken ct)
    {
        _ = NormalizeModel(model);
        if (options.Count != 0) throw new ProviderRequestException("Inworld workspace tokens cannot bind session settings; configure the session after connecting.");
        var key = Key();
        string[] parts;
        try { parts = new UTF8Encoding(false, true).GetString(Convert.FromBase64String(key)).Split(':'); }
        catch (Exception ex) when (ex is FormatException or DecoderFallbackException) { throw InvalidCredential(); }
        if (parts.Length != 2 || parts[0].Length == 0 || string.IsNullOrWhiteSpace(parts[1])
            || parts[0].Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.'))) throw InvalidCredential();
        var timestamp = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var signature = Encoding.UTF8.GetBytes("IW1" + parts[1]);
        foreach (var value in new[] { timestamp, Host, "ai.inworld.engine.v1.SessionTokens/GenerateSessionToken", nonce, "iw1_request" })
        {
            var next = HMACSHA256.HashData(signature, Encoding.UTF8.GetBytes(value));
            CryptographicOperations.ZeroMemory(signature);
            signature = next;
        }
        var authorization = $"ApiKey={parts[0]},DateTime={timestamp},Nonce={nonce},Signature={Convert.ToHexStringLower(signature)}";
        CryptographicOperations.ZeroMemory(signature);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var result = await SendAsync(HttpMethod.Post, "v1/sessionTokens/token:generate", new() { ["api_key"] = parts[0] },
            req => req.Headers.Authorization = new("IW1-HMAC-SHA256", authorization), timeout.Token, key, parts[1], authorization);
        var token = NeedText(result, "token");
        var expiry = Expiry(result["expirationTime"]);
        if (expiry is null || expiry <= DateTimeOffset.UtcNow.ToUnixTimeSeconds() || result.ContainsKey("type") && Text(result, "type") != "Bearer")
            throw new JsonException("Inworld returned an invalid realtime token lifetime or type.");
        result.Remove("token");
        result["url"] = Socket;
        result["webrtcUrl"] = $"https://{Host}/v1/realtime/calls";
        result["iceServersUrl"] = $"https://{Host}/v1/realtime/ice-servers";
        return new(token, expiry, Socket, result);
    }

    public async Task<RealtimeSessionResponse> CreateRealtimeSessionAsync(string model, RealtimeSessionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Sdp)) throw new ProviderRequestException("An SDP offer is required.");
        var session = BuildSession(NormalizeModel(model), request.SessionConfig);
        var result = await PostAsync("v1/realtime/calls", new() { ["sdp"] = request.Sdp, ["session"] = session }, ct, "Basic");
        var answer = NeedText(result, "sdp");
        if (!answer.StartsWith("v=0", StringComparison.Ordinal)) throw new JsonException("Inworld returned an invalid SDP answer.");
        return new() { SessionId = NeedText(result, "id"), Sdp = answer };
    }

    private static bool IsRealtimeModel(string model) => !model.StartsWith("inworld-tts-", StringComparison.OrdinalIgnoreCase)
        && !model.Contains("inworld-stt-", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeModel(string model)
    {
        if (string.IsNullOrWhiteSpace(model) || !IsRealtimeModel(model)) throw new ProviderRequestException("Select an Inworld realtime conversation model.");
        const string prefix = "SERVICE_PROVIDER_";
        if (!model.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return model;
        var slash = model.IndexOf('/');
        if (slash <= prefix.Length || slash == model.Length - 1) throw new ProviderRequestException("Invalid Inworld provider/model shortcut.");
        return model[prefix.Length..slash].ToLowerInvariant() + model[slash..];
    }

    private static JsonObject BuildSession(string model, RealtimeSessionConfig? config)
    {
        var session = new JsonObject { ["type"] = "realtime", ["model"] = model };
        if (config is null) return session;
        if (config.OutputAudioTranscription is not null) throw new ProviderRequestException("Inworld output transcription is automatic.");
        Put(session, "instructions", config.Instructions);
        Put(session, "output_modalities", config.OutputModalities);
        Put(session, "tools", config.Tools);
        var input = new JsonObject();
        var output = new JsonObject();
        if (config.InputAudioFormat is { } inputFormat) input["format"] = AudioFormat(inputFormat);
        if (config.OutputAudioFormat is { } outputFormat) output["format"] = AudioFormat(outputFormat);
        if (config.InputAudioTranscription is { } transcription)
        {
            if (transcription.Prompt is not null) throw new ProviderRequestException("Inworld transcription accepts native prompts, not prompt.");
            var stt = new JsonObject();
            Put(stt, "model", transcription.Model);
            Put(stt, "language", transcription.Language);
            input["transcription"] = stt;
        }
        if (config.HasTurnDetection)
        {
            input["turn_detection"] = null;
            if (config.TurnDetection is { Type: not "disabled" } vad)
            {
                if (vad.Type == "semantic-vad" && (vad.Threshold is not null || vad.SilenceDurationMs is not null || vad.PrefixPaddingMs is not null))
                    throw new ProviderRequestException("Inworld semantic VAD does not accept server VAD thresholds or timings.");
                var detection = new JsonObject { ["type"] = vad.Type.Replace('-', '_') };
                Put(detection, "threshold", vad.Threshold);
                Put(detection, "silence_duration_ms", vad.SilenceDurationMs);
                Put(detection, "prefix_padding_ms", vad.PrefixPaddingMs);
                input["turn_detection"] = detection;
            }
        }
        Put(output, "voice", config.Voice);
        var audio = new JsonObject();
        if (input.Count != 0) audio["input"] = input;
        if (output.Count != 0) audio["output"] = output;
        if (audio.Count != 0) session["audio"] = audio;

        if (config.ProviderOptions?.TryGetValue("inworld", out var native) == true && native.ValueKind != JsonValueKind.Null)
        {
            if (MediaHttp.Copy(native) is not JsonObject options || options.Count > 1 || options.Count == 1 && options["session"] is not JsonObject)
                throw new ProviderRequestException("Inworld provider options belong in providerOptions.inworld.session.");
            if (options["session"] is JsonObject overrides)
            {
                if (overrides.Any(p => p.Key is "sdp" or "transport" or "id" or "object" or "expires_at")
                    || overrides.ContainsKey("model") && Text(overrides, "model") != model
                    || overrides.ContainsKey("type") && Text(overrides, "type") != "realtime")
                    throw new ProviderRequestException("Inworld session options cannot override the routed model, transport or read-only fields.");
                Merge(session, overrides);
            }
        }
        if (session["audio"] is JsonObject audioObj && audioObj["input"] is JsonObject inputObj
            && inputObj["transcription"] is JsonObject sttObj && sttObj.ContainsKey("prompt"))
            throw new ProviderRequestException("Inworld transcription accepts native prompts, not prompt.");
        return session;
    }

    private static void Put<T>(JsonObject obj, string name, T value)
    {
        if (value is not null) obj[name] = JsonSerializer.SerializeToNode(value, MediaHttp.Json);
    }

    private static void Merge(JsonObject target, JsonObject source)
    {
        foreach (var (name, value) in source)
            if (target[name] is JsonObject child && value is JsonObject additions) Merge(child, additions);
            else target[name] = value?.DeepClone();
    }

    private static JsonObject AudioFormat(RealtimeAudioFormat format)
        => format.Type is "audio/pcm" or "audio/pcmu" or "audio/pcma" && (format.Rate is null or 24000)
            ? new() { ["type"] = format.Type, ["rate"] = 24000 }
            : throw new ProviderRequestException("Inworld audio requires PCM, PCMU or PCMA at 24000 Hz.");

    private static ProviderRequestException InvalidCredential() => new("Inworld session tokens require a valid Base64 key ID and secret.", 401);
}
