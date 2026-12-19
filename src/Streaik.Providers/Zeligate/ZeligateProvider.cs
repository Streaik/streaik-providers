using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class ZeligateRegistration
{
    public const string Id = "zeligate";

    public static IServiceCollection AddZeligate(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, Id, "https://voice.zeligate.com/v1/");
        return services.AddProvider<ZeligateProvider>(Id);
    }
}

internal sealed class ZeligateProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IStreamingSpeechProvider, IStreamingSpeechEventsProvider, IChatAudioRoutingProvider, IRealtimeTokenProvider
{
    private const string Id = ZeligateRegistration.Id;
    private const string Turbo = "zeli-turbo";
    private const string DefaultVoice = "zeli-voice-1";
    private const string Socket = "wss://voice.zeligate.com/v1/text-to-speech/";
    private static readonly Regex VoiceId = new(@"\A[A-Za-z0-9_-]{1,128}\z", RegexOptions.CultureInvariant);
    private static readonly Regex NativeFormat = new(@"\A[a-z0-9_]{1,40}\z", RegexOptions.CultureInvariant);
    private static readonly HashSet<string> SpeechFields = new(StringComparer.OrdinalIgnoreCase)
        { "input", "model", "text", "voice", "response_format", "stream_format", "instructions", "stream", "generation_config" };

    public bool IsSpeechModel(string model) => model == Turbo;
    public bool IsTranscriptionModel(string model) => false;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var key = credentials.GetApiKey(Id);
        if (string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var list = await NativeHttp.GetAsync<JsonElement>(client, "models", NativeHttp.Bearer(key), ct);
        foreach (var model in Array(list.ValueKind == JsonValueKind.Array ? list : Property(list, "data")))
        {
            if (String(model, "model_id") != Turbo) continue;
            yield return new() { Id = Turbo, Name = String(model, "name") ?? "Zeli Turbo", Type = "speech", Tags = ["realtime"],
                Description = String(model, "description") };
            yield break;
        }
    }

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakCoreAsync(Plan(request), false, headers, ct);

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakCoreAsync(Plan(request), true, headers, ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => StreamSpeechCoreAsync(Plan(request), request.Instructions, headers, ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Text is not { Length: > 0 } || request.Text.Any(part => part is null || part.Type != "text" || part.Text is null))
            throw new ProviderRequestException("Zeligate speech requires ordered text parts.");
        var voice = request.Text[0].Voice ?? request.Voice;
        if (request.Text.Any(part => (part.Voice ?? request.Voice) != voice || part.ProviderOptions?.ContainsKey(Id) == true))
            throw new ProviderRequestException("Zeligate HTTP streaming uses one voice and configuration per request.", 422);
        var options = ReadScoped(Id, request.ProviderOptions, SpeechFields);
        if (!string.IsNullOrWhiteSpace(request.Language)) options.TryAdd("language_code", JsonSerializer.SerializeToElement(request.Language));
        return StreamSpeechCoreAsync(Plan(new() { Model = request.Model, Input = string.Concat(request.Text.Select(part => part.Text)),
            Voice = voice, Speed = request.Speed, ResponseFormat = request.OutputFormat?.Type, AdditionalProperties = options }, request.OutputFormat?.Rate),
            request.Instructions, headers, ct);
    }

    private sealed record SpeechPlan(string Voice, string Format, Dictionary<string, JsonElement> Body);

    private SpeechPlan Plan(AudioSpeechRequest request, double? rate = null)
    {
        if (!IsSpeechModel(request.Model) || string.IsNullOrWhiteSpace(request.Input))
            throw new ProviderRequestException("Zeligate speech requires Zeli Turbo and nonempty text.", 422);
        var body = Read(Id, request.AdditionalProperties, SpeechFields);
        var voice = Take(body, "voice_id") ?? (string.IsNullOrWhiteSpace(request.Voice) ? DefaultVoice : request.Voice);
        CheckVoice(voice);
        var format = Take(body, "output_format") ?? OutputFormat(request.ResponseFormat, rate);
        if (!NativeFormat.IsMatch(format)) throw new ProviderRequestException("Invalid Zeligate output format.", 422);
        if (Take(body, "language") is { } language) body.TryAdd("language_code", JsonSerializer.SerializeToElement(language));
        if (request.Speed is { } speed)
        {
            var settings = body.TryGetValue("voice_settings", out var value) ? Copy(value) as JsonObject : new();
            if (settings is null) throw new ProviderRequestException("Zeligate voice_settings must be an object.", 422);
            if (!settings.ContainsKey("speed")) settings["speed"] = speed;
            Set(body, "voice_settings", settings);
        }
        Set(body, "text", request.Input);
        body.TryAdd("model_id", JsonSerializer.SerializeToElement(request.Model));
        return new(voice, format, body);
    }

    private static string? Take(Dictionary<string, JsonElement> fields, string name)
    {
        if (!fields.Remove(name, out var value)) return null;
        return value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text ? text
            : throw new ProviderRequestException($"Invalid Zeligate {name}.", 422);
    }

    private static string OutputFormat(string? format, double? rate) => format switch
    {
        null or "mp3" or "audio/mpeg" => "mp3_44100_128",
        "pcm" or "pcm16" or "audio/pcm" or "audio/l16" => $"pcm_{CheckedRate(rate)}",
        "wav" or "audio/wav" or "audio/x-wav" => $"wav_{CheckedRate(rate)}",
        "opus" or "ogg" or "audio/ogg" => "opus_48000_64",
        "ulaw" or "audio/basic" => "ulaw_8000",
        _ => format
    };

    private static int CheckedRate(double? rate) => rate switch
    {
        null => 24000,
        8000 or 16000 or 22050 or 24000 or 44100 or 48000 => (int)rate.Value,
        _ => throw new ProviderRequestException("Unsupported Zeligate audio rate.", 422)
    };

    private async Task<HttpResponseMessage> SpeakCoreAsync(SpeechPlan plan, bool stream, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        var key = RequiredKey(credentials, Id);
        var path = $"text-to-speech/{plan.Voice}{(stream ? "/stream" : "")}?output_format={plan.Format}";
        using var outbound = NativeHttp.Post(path, plan.Body, NativeHttp.Bearer(key), headers, Json, "audio/*");
        return await NativeHttp.SendAsync(client, outbound, ct);
    }

    private async IAsyncEnumerable<StreamingSpeechPart> StreamSpeechCoreAsync(SpeechPlan plan, string? instructions,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        using var response = await SpeakCoreAsync(plan, true, headers, ct);
        var mime = response.Content.Headers.ContentType?.MediaType;
        if (mime != "application/octet-stream" && mime?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) != true)
            throw new IOException("Zeligate returned an unexpected speech content type.");
        var metadata = NativeHttp.SafeResponseMetadataHeaders(response);
        if (response.Headers.TryGetValues("x-zeli-voice", out var voices)) metadata["x-zeli-voice"] = string.Join(", ", voices);
        var pcm = plan.Format.StartsWith("pcm_", StringComparison.Ordinal) && int.TryParse(plan.Format.AsSpan(4), out var rate) ? rate : (int?)null;
        yield return new SpeechStreamStartPart { Warnings = string.IsNullOrWhiteSpace(instructions) ? [] : [new { type = "unsupported", feature = "instructions" }] };
        yield return new SpeechResponseMetadataPart { Headers = metadata };
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[16384];
        var pending = 0;
        var bytes = 0L;
        while (await stream.ReadAsync(buffer.AsMemory(pending), ct) is > 0 and var length)
        {
            var size = length + pending;
            pending = pcm is not null ? size % 2 : 0;
            var whole = size - pending;
            if ((bytes += length) > 32 * 1024 * 1024) throw new IOException("Zeligate audio exceeds the size limit.");
            if (whole > 0) yield return new SpeechAudioPart { Audio = Convert.ToBase64String(buffer, 0, whole),
                AudioFormat = new() { Type = pcm is null ? mime! : "audio/pcm", Rate = pcm } };
            if (pending == 1) buffer[0] = buffer[whole];
        }
        if (bytes == 0 || pending != 0) throw new IOException("Zeligate returned incomplete audio.");
        yield return new SpeechFinishPart { ProviderMetadata = Metadata(Id, new { headers = metadata }) };
    }

    public async Task<RealtimeTokenResponse> CreateRealtimeTokenAsync(string model, RealtimeTokenRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(model)) throw new ProviderRequestException("Zeligate realtime speech requires Zeli Turbo.", 422);
        RealtimeOptions.ValidateNativeConfig(request.SessionConfig);
        var options = RealtimeOptions.Read(request, Id);
        if (options.Any(item => item.Key is not ("ttl_seconds" or "voice_id")))
            throw new ProviderRequestException("Use the native Zeligate token options.", 422);
        var voice = DefaultVoice;
        if (options.TryGetPropertyValue("voice_id", out var selected))
        {
            if (selected is not JsonValue userVoice || !userVoice.TryGetValue<string>(out var id) || id is null)
                throw new ProviderRequestException("Invalid Zeligate voice identifier.", 422);
            voice = id;
        }
        CheckVoice(voice);
        var ttl = 300;
        if (options.TryGetPropertyValue("ttl_seconds", out var requested))
        {
            if (requested is not JsonValue value || !value.TryGetValue<int>(out ttl))
                throw new ProviderRequestException("Zeligate ttl_seconds must be an integer.", 422);
            ttl = Math.Clamp(ttl, 30, 600);
        }
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var result = await NativeHttp.PostAsync<object, JsonElement>(client, "tokens/ephemeral", new { ttl_seconds = ttl },
            NativeHttp.Bearer(key), headers, Json, ct);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (String(result, "scope") != "tts" || String(result, "token") is not { Length: > 9 and <= 4096 } token || token == key
            || !token.StartsWith("zsk_temp_", StringComparison.Ordinal) || !token.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.')
            || Property(result, "expires_at") is not { ValueKind: JsonValueKind.Number } expiry || !expiry.TryGetInt64(out var expires)
            || expires <= now || expires > now + ttl + 5)
            throw new ProviderRequestException("Zeligate returned invalid ephemeral credentials.", 502);
        return new() { Token = token, ExpiresAt = expires, Url = $"{Socket}{voice}/stream-input" };
    }

    private static void CheckVoice(string voice)
    {
        if (!VoiceId.IsMatch(voice)) throw new ProviderRequestException("Invalid Zeligate voice identifier.", 422);
    }
}
