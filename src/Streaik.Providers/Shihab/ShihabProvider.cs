using System.Globalization;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;
using static Streaik.Providers.HttpSpeechMedia;

namespace Streaik.Providers;

public static class ShihabRegistration
{
    public static IServiceCollection AddShihab(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ShihabProvider.Id, "https://api.shihab.co.uk/v1/");
        return services.AddProvider<ShihabProvider>(ShihabProvider.Id);
    }
}

internal sealed class ShihabProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IChatAudioRoutingProvider, IStreamingSpeechProvider, ITranscriptionProvider, IRealtimeTokenProvider
{
    internal const string Id = "shihab";
    private const string Asr = "shihab-asr-v1", Tts = "shihab-tts-v1";
    private static readonly HashSet<string> Controls = ["model", "file", "stream"];

    public bool IsSpeechModel(string model) => model == Tts || model.Split('/') is [Tts, { Length: > 0 }];
    public bool IsTranscriptionModel(string model) => model == Asr;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { Length: > 0 } key) yield break;
        using var client = clients.CreateClient(Id);
        var catalog = await NativeHttp.GetAsync<JsonElement>(client, "models", h => h.Authorization = new("Bearer", key), ct);
        foreach (var item in Array(Property(catalog, "data")))
        {
            var id = String(item, "id");
            var modes = Array(Property(item, "modes")).Where(m => m.ValueKind == JsonValueKind.String).Select(m => m.GetString()).ToHashSet();
            var live = id == Asr && modes.Contains("streaming");
            if ((id, String(item, "type")) is not ((Asr, "asr") or (Tts, "tts"))) continue;
            if (id == Asr ? !live && !modes.Contains("prerecorded") : !modes.Contains("speak")) continue;
            var native = SafeResult(item, key);
            var pricing = Property(native, "pricing");
            var rate = id == Tts ? Property(pricing, "per_1k_characters_usd") : Property(pricing, "prerecorded_per_min_usd");
            var price = decimal.TryParse(rate.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var amount) && amount >= 0
                ? new ModelPricing { Input = amount / (id == Tts ? 1000m : 60m) } : null;
            var description = Describe(native);
            yield return new() { Id = id, Name = String(item, "name") ?? id, Type = id == Asr ? "transcription" : "speech",
                OwnedBy = Id, Tags = live ? ["realtime"] : null, Description = description, Pricing = price };
            if (id != Tts) continue;
            foreach (var voice in Array(Property(native, "voices")))
            {
                var name = String(voice, "id") ?? (voice.ValueKind == JsonValueKind.String ? voice.GetString() : null);
                if (string.IsNullOrWhiteSpace(name) || !NativeVideoMedia.ValidId(name)) continue;
                yield return new() { Id = $"{Tts}/{name}", Name = String(voice, "name") ?? name, Type = "speech", OwnedBy = Id,
                    Tags = ["voice"], Description = Describe(voice), Pricing = price };
            }
        }
    }

    private static string? Describe(JsonElement item)
    {
        var details = new List<string>();
        foreach (var name in new[] { "version", "languages", "dialects", "modes", "formats", "sample_rate", "max_characters", "name_ar", "dialect", "gender", "default" })
        {
            var field = Property(item, name);
            if (field.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) continue;
            var value = field.ValueKind == JsonValueKind.Array ? string.Join(", ", Array(field).Select(v => v.ToString())) : field.ToString();
            if (value.Length > 0) details.Add($"{name.Replace('_', ' ')}: {value}");
        }
        // A single catalog rate cannot express the separate live and prerecorded prices.
        if (Property(item, "pricing") is { ValueKind: JsonValueKind.Object } pricing)
            foreach (var pair in pricing.EnumerateObject())
                if (pair.Value.ValueKind is JsonValueKind.Number or JsonValueKind.String)
                    details.Add($"{pair.Name.Replace('_', ' ')}: {pair.Value}");
        return details.Count > 0 ? string.Join("; ", details) : null;
    }

    public async Task<RealtimeTokenResponse> CreateRealtimeTokenAsync(string model, RealtimeTokenRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (model != Asr) throw new ProviderRequestException("Only Shihab ASR supports realtime.", 422);
        RealtimeOptions.ValidateNativeConfig(request.SessionConfig);
        var settings = RealtimeOptions.Read(request, Id);
        var ttl = 60;
        if (settings.Any(p => p.Key != "ttl_seconds") || settings.ContainsKey("ttl_seconds") &&
            (settings["ttl_seconds"] is not System.Text.Json.Nodes.JsonValue value || !value.TryGetValue(out ttl) || ttl is < 30 or > 3600))
            throw new ProviderRequestException("Only ttl_seconds (30–3600) is supported for Shihab grants.");
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var grant = await JsonAsync<JsonElement>(client, HttpMethod.Post, "auth/grant", JsonContent.Create(new { ttl_seconds = ttl }), "Bearer", key, headers, ct);
        var token = RealtimeOptions.Required(grant, "token", key);
        var now = DateTimeOffset.UtcNow;
        if (!token.StartsWith("sht_", StringComparison.Ordinal) || token.Length <= 4 || token.Any(char.IsWhiteSpace)
            || RealtimeOptions.ReadDate(String(grant, "expires_at")) is not { } expires || expires <= now || expires > now.AddSeconds(ttl + 5))
            throw new JsonException("Invalid Shihab streaming grant.");
        return new() { Token = token, ExpiresAt = expires.ToUnixTimeSeconds(), Url = "wss://api.shihab.co.uk/v1/listen/stream" };
    }

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model) || request.Input?.Trim() is not { Length: > 0 } text || text.EnumerateRunes().Count() > 2000)
            throw new ProviderRequestException("Shihab speech requires 1–2000 characters and a TTS model.", 422);
        var options = SpeechPayload(Id, request);
        if (options["speed"] != null || options["instructions"] != null)
            throw new ProviderRequestException("Shihab does not support speed or instructions.", 422);
        var voice = request.Model == Tts ? options["voice"]?.ToString() : request.Model[(Tts.Length + 1)..];
        var dialect = options["dialect"]?.ToString();
        // Voice IDs are opaque. Let Shihab validate the pair, including newly added voices.
        var format = (options["format"] ?? options["response_format"])?.ToString() switch
        {
            null or "mp3" or "audio/mpeg" or "audio/mp3" => "mp3", "wav" or "audio/wav" => "wav", "pcm" or "audio/pcm" => "pcm",
            _ => throw new ProviderRequestException("Shihab supports MP3, WAV and PCM.", 422)
        };
        var payload = new { text, model = Tts, voice, dialect, format };
        using var client = clients.CreateClient(Id);
        using var response = await SendAsync(client, HttpMethod.Post, "speak", JsonContent.Create(payload, options: Json), "Bearer", RequiredKey(credentials, Id), headers, ct);
        var captured = AudioHeaders(response, "X-Characters", "X-Cost-Usd", "X-Sample-Rate", "X-Model", "X-Voice");
        var rate = int.TryParse(captured.GetValueOrDefault("X-Sample-Rate"), out var hz) && hz > 0 ? hz : (int?)null;
        if (format == "pcm" && rate is null) throw new IOException("Missing Shihab PCM sample rate.");
        var usage = JsonSerializer.SerializeToElement(new {
            characters = int.TryParse(captured.GetValueOrDefault("X-Characters"), out var count) ? count : (int?)null,
            cost_usd = captured.GetValueOrDefault("X-Cost-Usd") }, Json);
        var metadata = Metadata(Id, new { headers = captured, audioFormat = format, sampleRate = rate, usage });
        AttachCost(metadata, usage);
        return BinarySpeech(response, captured, metadata, usage);
    }

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var content = new StreamContent(audio);
        content.Headers.ContentType = MediaTypeHeaderValue.TryParse(mediaType, out var type) ? type : new("application/octet-stream");
        return ListenAsync(model, content, null, language, options, headers, ct);
    }

    internal Task<TranscriptionResponse> TranscribeUrlAsync(string model, string url, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ListenAsync(model, JsonContent.Create(new { url }), url, language, options, headers, ct);

    private async Task<TranscriptionResponse> ListenAsync(string model, HttpContent content, string? url, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var body = content;
        if (model != Asr) throw new ProviderRequestException("Expected Shihab ASR.", 422);
        var fields = Read(Id, options, Controls);
        var query = new List<string> { "model=" + Asr };
        if ((language ?? StringOption(fields, "language")) is { Length: > 0 } lang) query.Add("language=" + Uri.EscapeDataString(lang));
        foreach (var name in new[] { "numerals", "diarize" })
            if (fields.TryGetValue(name, out var flag))
                query.Add(name + "=" + (bool.TryParse(flag.ToString(), out var enabled) ? enabled ? "true" : "false" : throw new ProviderRequestException($"Expected boolean {name}.")));
        var timestamps = StringOption(fields, "timestamps");
        foreach (var name in new[] { "timestamp_granularities", "timestamp_granularities[]" })
            if (fields.TryGetValue(name, out var value))
            {
                if (value.ValueKind == JsonValueKind.Array ? Array(value).Any(v => v.ToString() != "segment") : value.ToString() != "segment")
                    throw new ProviderRequestException("Shihab only supports segment timestamps.", 422);
                timestamps ??= "segment";
            }
        if (timestamps is not (null or "none" or "segment") || timestamps == "none" && query.Contains("diarize=true"))
            throw new ProviderRequestException("Shihab diarization requires segment timestamps.", 422);
        if (timestamps != null) query.Add("timestamps=" + timestamps);
        if (fields.TryGetValue("tag", out var tags))
        {
            if (tags.ValueKind == JsonValueKind.Array && tags.GetArrayLength() > 5) throw new ProviderRequestException("At most five tags are allowed.");
            foreach (var tag in tags.ValueKind == JsonValueKind.Array ? Array(tags) : [tags])
                query.Add("tag=" + Uri.EscapeDataString(tag.ValueKind == JsonValueKind.String ? tag.GetString()! : throw new ProviderRequestException("Expected string tag.")));
        }
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var response = await SendAsync(client, HttpMethod.Post, "listen?" + string.Join('&', query), body, "Bearer", key, headers, ct);
        var raw = SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key, url);
        var result = Transcript(Id, raw, String(raw, "transcript") ?? throw new JsonException("Missing Shihab transcript."),
            String(raw, "language") ?? language, Number(raw, "duration") ?? Number(Property(raw, "usage"), "audio_seconds"),
            Segments(Property(raw, "segments"), "start", "end").ToArray(), response);
        result.Usage = NativeUsage(raw);
        if (result.Usage is { } usage) AttachCost(result.ProviderMetadata!, usage);
        return result;
    }

    private static void AttachCost(Dictionary<string, JsonElement> metadata, JsonElement usage)
    {
        if (decimal.TryParse(Property(usage, "cost_usd").ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var cost) && cost >= 0)
            metadata["gateway"] = JsonSerializer.SerializeToElement(new { cost });
    }
}
