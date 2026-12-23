using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class VoicelyRegistration
{
    public static IServiceCollection AddVoicely(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, VoicelyProvider.Id, (_, client) =>
        {
            client.BaseAddress = new("https://api.tryvoicely.com/v1/");
            client.Timeout = TimeSpan.FromSeconds(180);
        });
        return services.AddProvider<VoicelyProvider>(VoicelyProvider.Id, "Idempotency-Key");
    }
}

internal sealed class VoicelyProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IStreamingSpeechProvider, IChatAudioRoutingProvider
{
    internal const string Id = "voicely";
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "model_id", "input", "text", "speed", "instructions", "response_format", "stream_format", "stream",
        "xi-api-key", "xi_api_key", "xiApiKey", "key", "token", "cookie", "endpoint", "url", "idempotency-key", "idempotency_key"
    };
    private static readonly string[] ResponseHeaders =
    [
        "X-Voicely-Request-Id", "X-Voicely-Ignored-Parameters", "X-Voicely-Voice-Requested", "X-Voicely-Voice-Used",
        "X-Voicely-Characters-Input", "X-Voicely-Characters-Charged", "X-Voicely-Characters-Reserved", "X-Voicely-Charge-Status",
        "X-Voicely-Character-Balance", "X-Voicely-Spend-Limit-Reset", "Deprecation"
    ];

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { Length: > 0 } key) yield break;
        using var client = clients.CreateClient(Id);
        var auth = Authenticate(key);
        var catalog = await NativeHttp.GetAsync<JsonElement>(client, "models", auth, ct);
        var models = catalog.ValueKind == JsonValueKind.Array ? catalog : Property(catalog, "models");
        if (models.ValueKind == JsonValueKind.Undefined) models = Property(catalog, "data");
        if (models.ValueKind != JsonValueKind.Array) throw new JsonException("Voicely did not return a model list.");

        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in models.EnumerateArray())
        {
            var model = String(row, "model_id") ?? String(row, "id");
            if (!IsEngine(model) || Property(row, "can_do_text_to_speech").ValueKind == JsonValueKind.False) continue;
            var name = String(row, "name") ?? model!;
            if (found.TryAdd(model!, name)) yield return Entry(model!, name, String(row, "description"));
        }
        if (found.Count == 0) yield break;
        var listing = await NativeHttp.GetAsync<JsonElement>(client, "voices", auth, ct);
        var voices = Property(listing, "voices");
        if (voices.ValueKind != JsonValueKind.Array) throw new JsonException("Voicely did not return a voice list.");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in voices.EnumerateArray())
        {
            if (String(row, "voice_id") is not { } voice || !NativeVideoMedia.ValidId(voice) || !seen.Add(voice)) continue;
            var voiceName = String(row, "name") ?? voice;
            foreach (var model in Array(Property(row, "available_for_models")).Where(m => m.ValueKind == JsonValueKind.String).Select(m => m.GetString()!).Distinct(StringComparer.Ordinal))
                if (found.TryGetValue(model, out var modelName))
                    yield return Entry($"{model}/{voice}", $"{modelName} · {voiceName}", String(row, "description"), ["voice"]);
        }

        static Model Entry(string id, string name, string? description, string[]? tags = null)
            => new() { Id = id, Name = name, Description = description, OwnedBy = Id, Type = "speech", Tags = tags };
    }

    public bool IsSpeechModel(string model) => model.Split('/', 2) is [var engine, ..] && IsEngine(engine);
    public bool IsTranscriptionModel(string model) => false;

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SendAsync(request, headers, stream: false, ct);

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SendAsync(request, headers, stream: true, ct);

    private async Task<HttpResponseMessage> SendAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, bool stream, CancellationToken ct)
    {
        var parts = request.Model.Split('/', 2);
        if (!IsEngine(parts[0])) throw new ProviderRequestException("Choose a Voicely speech model.", 422);
        var options = Read(Id, request.AdditionalProperties, Reserved);
        var voice = parts.Length == 2 ? parts[1] : request.Voice ?? StringOption(options, "voice_id") ?? StringOption(options, "voice");
        if (!NativeVideoMedia.ValidId(voice)) throw new ProviderRequestException("Choose a Voicely voice.", 422);
        options.Remove("voice_id");
        options.Remove("voice");
        var nativeFormat = options.Remove("output_format", out var output)
            ? ProviderErrorText.ReadString(output) ?? throw new ProviderRequestException("Voicely output_format must be a string.", 422)
            : null;
        if (options.Remove("language", out var language)) options.TryAdd("language_code", language);
        var format = nativeFormat ?? request.ResponseFormat;
        var (token, mime, audioFormat, rate, encoding) = (format, nativeFormat is not null) switch
        {
            (null or "mp3" or "audio/mpeg", false) or ("mp3_44100_128", _) => ("mp3_44100_128", "audio/mpeg", "mp3", 44100, (string?)null),
            ("pcm" or "pcm16" or "audio/pcm", false) or ("pcm_24000", _) => ("pcm_24000", "audio/pcm", "pcm", 24000, "pcm_s16le"),
            ("pcm_16000", _) => ("pcm_16000", "audio/pcm", "pcm", 16000, "pcm_s16le"),
            ("mulaw" or "audio/basic", false) or ("ulaw_8000", _) => ("ulaw_8000", "audio/basic", "mulaw", 8000, "mulaw"),
            _ => throw new ProviderRequestException("Voicely supports mp3_44100_128, pcm_24000, pcm_16000, and ulaw_8000 over HTTP.", 422)
        };
        Set(options, "text", request.Input);
        Set(options, "model_id", parts[0]);

        var forwarded = new Dictionary<string, string>();
        if (headers.TryGetValue("Idempotency-Key", out var idempotency))
        {
            if (idempotency.Length is < 1 or > 128 || idempotency.Any(ch => ch is < '!' or > '~'))
                throw new ProviderRequestException("Voicely Idempotency-Key must be 1–128 printable ASCII characters without spaces.");
            forwarded["Idempotency-Key"] = idempotency;
        }
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var path = "text-to-speech/" + Uri.EscapeDataString(voice!) + (stream ? "/stream" : "")
            + (format is null ? "" : "?output_format=" + token);
        using var message = NativeHttp.Post(path, options, Authenticate(key), forwarded, Json, mime);
        using var response = await NativeHttp.SendAsync(client, message, ct, ErrorText);
        var audio = response.Content;
        if (!string.Equals(audio.Headers.ContentType?.MediaType, mime, StringComparison.OrdinalIgnoreCase) || audio.Headers.ContentLength == 0)
            throw new IOException("Voicely did not return the requested audio format.");
        if (encoding is not null)
        {
            // The format token fixes the raw sample rate. Keep a single authoritative rate in the gateway content type.
            var contentType = audio.Headers.ContentType!;
            foreach (var parameter in contentType.Parameters.Where(p => p.Name.Equals("rate", StringComparison.OrdinalIgnoreCase)).ToArray())
                contentType.Parameters.Remove(parameter);
            contentType.Parameters.Add(new NameValueHeaderValue("rate", rate.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }
        var safe = HttpSpeechAudio.Headers(response, key, ResponseHeaders);
        if (encoding is not null) safe["X-Sample-Rate"] = rate.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return HttpSpeechAudio.Take(response, Id, safe, audioFormat, rate, encoding);
    }

    private static Action<HttpRequestHeaders> Authenticate(string key) => headers => headers.Add("xi-api-key", key);
    private static bool IsEngine(string? model) => NativeVideoMedia.ValidId(model)
        && (model!.StartsWith("voicely-", StringComparison.Ordinal) || model == "eleven_v3");

    private static string? ErrorText(JsonElement body)
    {
        var message = ProviderErrorText.FromJson(body);
        var code = String(body, "code");
        return NativeVideoMedia.ValidId(code) ? $"{code}: {message ?? "Voicely rejected the request."}" : message;
    }
}
