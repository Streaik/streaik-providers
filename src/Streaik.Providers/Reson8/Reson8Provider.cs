using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.HttpFileTranscription;

namespace Streaik.Providers;

public static class Reson8Registration
{
    public static IServiceCollection AddReson8(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, Reson8Provider.Id, "https://api.reson8.dev/v1/");
        return services.AddProvider<Reson8Provider>(Reson8Provider.Id);
    }
}

internal sealed class Reson8Provider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, ITranscriptionProvider, IChatAudioRoutingProvider, IRealtimeTokenProvider
{
    internal const string Id = "reson8";
    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct) => StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct);
    public bool IsSpeechModel(string model) => false;
    public bool IsTranscriptionModel(string model) => model is "rumble-2" or "resonant-1" or "rumble-2-flash";

    public async Task<RealtimeTokenResponse> CreateRealtimeTokenAsync(string model, RealtimeTokenRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (model is not ("rumble-2" or "resonant-1")) throw new ProviderRequestException("Choose a Reson8 realtime model.");
        RealtimeOptions.ValidateNativeConfig(request.SessionConfig);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var expiry = DateTimeOffset.UtcNow.AddSeconds(600).ToUnixTimeSeconds();
        var body = await JsonAsync<JsonElement>(client, HttpMethod.Post, "auth/token", null, "ApiKey", key, MediaJob.EmptyHeaders, ct);
        var token = RealtimeOptions.Required(body, "access_token", key);
        if (String(body, "token_type") != "Bearer" || Number(body, "expires_in") != 600 || token.Contains(key, StringComparison.Ordinal)
            || token.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.')))
            throw new JsonException("Invalid Reson8 token response.");
        return new() { Token = token, ExpiresAt = expiry, Url = "wss://api.reson8.dev/v1/speech-to-text/realtime" };
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Unknown Reson8 model.");
        var fields = NativeMediaOptions.Read(Id, options, new HashSet<string> { "model" }, legacyMetadata: true);
        if (!string.IsNullOrWhiteSpace(language)) NativeMediaOptions.Set(fields, "language", language);
        if (model != "rumble-2-flash")
        {
            fields.TryAdd("include_timestamps", JsonSerializer.SerializeToElement(true));
            fields.TryAdd("include_language", JsonSerializer.SerializeToElement(true));
        }
        var path = "speech-to-text/prerecorded?model=" + model;
        foreach (var (name, value) in fields)
        {
            if (name is not ("encoding" or "sample_rate" or "channels" or "language" or "phrases" or "custom_model_id" or "bias_strength"
                or "include_timestamps" or "include_words" or "include_language" or "include_confidence" or "diarize" or "max_speakers"
                or "filler_mode" or "number_format") || value.ValueKind == JsonValueKind.Null) continue;
            if (name == "number_format" && model != "rumble-2" || name == "language" && value.ToString() == "auto") continue;
            var param = value.ValueKind switch
            {
                JsonValueKind.String => value.GetString()!,
                JsonValueKind.Array when name is "phrases" or "language" => string.Join(',', value.EnumerateArray().Select(v => v.GetString())),
                JsonValueKind.True or JsonValueKind.False or JsonValueKind.Number => value.GetRawText(),
                _ => throw new ProviderRequestException($"Invalid Reson8 {name}.")
            };
            path += $"&{name}={Uri.EscapeDataString(param)}";
        }
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var content = new StreamContent(audio);
        content.Headers.ContentType = new("application/octet-stream");
        using var response = await SendAsync(client, HttpMethod.Post, path, content, "ApiKey", key, headers, ct);
        var body = NativeMediaOptions.SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key);
        var segments = Array(Property(body, "segments")).ToArray();
        var words = Array(Property(body, "words")).Concat(segments.SelectMany(s => Array(Property(s, "words"))));
        return new()
        {
            Text = String(body, "text") ?? throw new JsonException("Missing Reson8 transcript."),
            Language = String(body, "language"), DurationInSeconds = Number(body, "duration_ms") / 1000,
            Segments = Timed(segments.Length == 0 ? [body] : segments), Words = Timed(words),
            ProviderMetadata = NativeMediaOptions.Metadata(Id, body),
            Response = new() { Body = body, ModelId = model, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(response) }
        };
    }

    private static TranscriptionSegment[] Timed(IEnumerable<JsonElement> items) =>
        (from item in items let start = Number(item, "start_ms") let duration = Number(item, "duration_ms")
         where start >= 0 && duration >= 0 && String(item, "text") != null
         select new TranscriptionSegment { Text = String(item, "text")!, StartSecond = start!.Value / 1000,
             EndSecond = (start.Value + duration!.Value) / 1000 }).ToArray();
}
