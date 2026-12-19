using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class EvomLabsRegistration
{
    public const string Id = "evomlabs";

    public static IServiceCollection AddEvomLabs(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, Id, "https://studio.evomlabs.com/");
        return services.AddProvider<EvomLabsProvider>(Id);
    }
}

internal sealed partial class EvomLabsProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, ISpeechProvider, IStreamingSpeechEventsProvider, IChatAudioRoutingProvider,
      ITranscriptionProvider, IStreamingTranscriptionProvider, IRealtimeTokenProvider
{
    private const string Id = EvomLabsRegistration.Id;
    private const string Speech = "loly-3.5";
    private const string Stt = "loli-2.0";
    private const string Socket = "wss://studio.evomlabs.com/ws/tts/stream";
    private static readonly HashSet<string> SpeechFields = new(StringComparer.OrdinalIgnoreCase)
        { "input", "model", "text", "voice", "response_format", "stream_format", "instructions", "stream" };

    public bool IsSpeechModel(string model) => model == Speech;
    public bool IsTranscriptionModel(string model) => model == Stt;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        ct.ThrowIfCancellationRequested();
        var key = credentials.GetApiKey(Id);
        if (string.IsNullOrWhiteSpace(key)) yield break;

        // Account keys may use both models; Evom Labs enforces the enabled permissions on each request.
        if (!IsSttKey(key))
            yield return new() { Id = Speech, Name = "Loly 3.5", Type = "speech", Tags = ["realtime"] };
        if (!IsVoiceKey(key))
            yield return new() { Id = Stt, Name = "Loli 2.0", Type = "transcription" };
    }

    private static bool IsSttKey(string key) => key.StartsWith("stt_sk_", StringComparison.Ordinal);
    private static bool IsVoiceKey(string key) => key.StartsWith("vc_sk_", StringComparison.Ordinal);

    private string SpeechKey()
    {
        var key = RequiredKey(credentials, Id);
        if (IsSttKey(key)) throw new ProviderRequestException("Evom Labs speech requires an account or voice key.", 401);
        return key;
    }

    private Dictionary<string, JsonElement> SpeechBody(AudioSpeechRequest request, bool streaming)
    {
        if (!IsSpeechModel(request.Model) || string.IsNullOrWhiteSpace(request.Input) || request.Input.Length > 5000)
            throw new ProviderRequestException("Evom Labs HTTP speech requires Loly 3.5 and 1–5000 characters.", 422);
        var body = Read(Id, request.AdditionalProperties, SpeechFields);
        Set(body, "text", request.Input);
        if (!string.IsNullOrWhiteSpace(request.Voice)) body.TryAdd("voice_id", JsonSerializer.SerializeToElement(request.Voice));
        if (request.Speed is { } speed) body.TryAdd("speed", JsonSerializer.SerializeToElement(speed));
        if (!streaming && request.ResponseFormat is { } format && !body.ContainsKey("format"))
            Set(body, "format", format switch { "audio/mpeg" => "mp3", "audio/wav" or "audio/x-wav" => "wav", _ => format });
        return body;
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = SpeechBody(request, false);
        var key = SpeechKey();
        using var client = clients.CreateClient(Id);
        using var outbound = NativeHttp.Post("api/v1/tts/bytes", body, NativeHttp.Bearer(key), headers, Json, "audio/*");
        var response = await NativeHttp.SendAsync(client, outbound, ct);
        var format = response.Content.Headers.ContentType?.MediaType;
        if (format is not ("audio/wav" or "audio/mpeg" or "audio/x-wav"))
        {
            response.Dispose();
            throw new IOException("Evom Labs returned unexpected speech content.");
        }
        var native = NativeHttp.SafeResponseMetadataHeaders(response);
        foreach (var name in new[] { "X-OriAgent-Format", "X-OriAgent-Sample-Rate", "X-OriAgent-Chars-Deducted" })
            if (response.Headers.TryGetValues(name, out var values)) native[name] = string.Join(", ", values);
        var captured = new SpeechProviderResponse(response.Content, Metadata(Id, new { headers = native }));
        foreach (var (name, value) in native) captured.Headers.TryAddWithoutValidation(name, value);
        response.Content = null; // Transfer ownership of the audio stream to the gateway.
        response.Dispose();
        return captured;
    }

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => StreamSpeechCoreAsync(request, false, headers, ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Text is not { Length: > 0 } || request.Text.Any(part => part is null || part.Type != "text" || part.Text is null))
            throw new ProviderRequestException("Evom Labs speech requires ordered text parts.");
        var voice = request.Text[0].Voice ?? request.Voice;
        if (request.Text.Any(part => (part.Voice ?? request.Voice) != voice || part.ProviderOptions?.ContainsKey(Id) == true))
            throw new ProviderRequestException("Evom Labs SSE uses one voice and configuration per request.", 422);
        if (request.OutputFormat?.Rate is { } rate && rate != 24000)
            throw new ProviderRequestException("Evom Labs SSE outputs 24 kHz PCM.", 422);
        var options = ReadScoped(Id, request.ProviderOptions, SpeechFields);
        if (!string.IsNullOrWhiteSpace(request.Language)) options.TryAdd("language", JsonSerializer.SerializeToElement(request.Language));
        return StreamSpeechCoreAsync(new() { Model = request.Model, Input = string.Concat(request.Text.Select(part => part.Text)),
            Voice = voice, Speed = request.Speed, Instructions = request.Instructions, AdditionalProperties = options }, request.IncludeRawChunks == true, headers, ct);
    }

    private async IAsyncEnumerable<StreamingSpeechPart> StreamSpeechCoreAsync(AudioSpeechRequest request, bool raw,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var body = SpeechBody(request, true);
        var key = SpeechKey();
        using var client = clients.CreateClient(Id);
        using var outbound = NativeHttp.Post("api/v1/tts/sse", body, NativeHttp.Bearer(key), headers, Json, "text/event-stream");
        using var response = await NativeHttp.SendAsync(client, outbound, ct);
        var started = false;
        var sequence = 0;
        long bytes = 0;
        await foreach (var (eventName, data) in NativeHttp.ReadNamedSseAsync(response, ct))
        {
            using var doc = JsonDocument.Parse(data);
            var part = doc.RootElement;
            if (eventName == "error") throw new ProviderRequestException("Evom Labs failed to generate speech.", 502);
            if (eventName == "start" && !started && Int(part, "sample_rate") == 24000 && Int(part, "channels") == 1
                && String(part, "format") == "pcm_s16le" && String(part, "encoding") == "base64")
            {
                started = true;
                var warnings = new List<object>();
                if (!string.IsNullOrWhiteSpace(request.Instructions)) warnings.Add(new { type = "unsupported", feature = "instructions" });
                if (body.TryGetValue("duration", out var duration) && duration.ValueKind != JsonValueKind.Null)
                    warnings.Add(new { type = "ignored", feature = "duration" });
                yield return new SpeechStreamStartPart { Warnings = warnings };
                yield return new SpeechResponseMetadataPart { Headers = NativeHttp.SafeResponseMetadataHeaders(response), Body = SafeResult(part, key) };
            }
            else if (eventName == "audio" && started && Int(part, "sequence") is { } next && next > sequence && String(part, "audio") is { Length: > 0 } audio)
            {
                sequence = next;
                var pcm = Convert.FromBase64String(audio);
                if (pcm.Length == 0 || pcm.Length % 2 != 0 || (bytes += pcm.Length) > 32 * 1024 * 1024)
                    throw new IOException("Invalid Evom Labs audio frame.");
                yield return new SpeechAudioPart { Audio = audio, AudioFormat = new() { Type = "audio/pcm", Rate = 24000 } };
            }
            else if (eventName == "done" && bytes > 0)
            {
                var finish = SafeResult(part, key);
                if (raw) yield return new SpeechRawPart { RawValue = finish };
                yield return new SpeechFinishPart { ProviderMetadata = Metadata(Id, finish) };
                yield break;
            }
            else throw new IOException("Unexpected Evom Labs speech event.");
            if (raw) yield return new SpeechRawPart { RawValue = SafeResult(part, key) };
        }
        throw new IOException("Evom Labs ended speech without a completion event.");
    }

    public async Task<RealtimeTokenResponse> CreateRealtimeTokenAsync(string model, RealtimeTokenRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(model)) throw new ProviderRequestException("Evom Labs only offers ephemeral credentials for Loly 3.5 speech.", 422);
        RealtimeOptions.ValidateNativeConfig(request.SessionConfig);
        var options = RealtimeOptions.Read(request, Id);
        if (options.Any(item => item.Key is not ("text_length" or "voice_id")) || options["text_length"] is not JsonValue length
            || !length.TryGetValue<int>(out var count) || count is < 1 or > 10000)
            throw new ProviderRequestException("Evom Labs stream tokens require text_length from 1 to 10000.", 422);
        if (options.ContainsKey("voice_id") && (options["voice_id"] is not JsonValue voice || !voice.TryGetValue<string>(out var id)
            || id is not { Length: > 0 and <= 256 } || string.IsNullOrWhiteSpace(id) || id.Any(char.IsControl)))
            throw new ProviderRequestException("Invalid Evom Labs voice_id.", 422);
        var key = SpeechKey();
        using var client = clients.CreateClient(Id);
        var issued = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var result = await NativeHttp.PostAsync<JsonObject, JsonElement>(client, "api/v1/tts/stream-token", options,
            NativeHttp.Bearer(key), headers, Json, ct);
        var data = Property(result, "data");
        if (Property(result, "ok").ValueKind != JsonValueKind.True || String(data, "ws_url") != Socket
            || Int(data, "expires_in") is not int ttl || ttl is < 1 or > 60 || Int(data, "max_length") != count
            || String(data, "stream_token") is not { Length: > 0 and <= 4096 } token || token == key
            || token.Contains("_sk_live_", StringComparison.OrdinalIgnoreCase) || token.Contains("_ak_live_", StringComparison.OrdinalIgnoreCase)
            || !token.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '~'))
            throw new ProviderRequestException("Evom Labs returned invalid stream credentials.", 502);
        var expires = issued + ttl;
        if (expires <= DateTimeOffset.UtcNow.ToUnixTimeSeconds()) throw new ProviderRequestException("Evom Labs issued an expired stream token.", 502);
        return new() { Token = token, ExpiresAt = expires, Url = Socket };
    }

    private static int? Int(JsonElement item, string name)
        => Property(item, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) ? number : null;
}
