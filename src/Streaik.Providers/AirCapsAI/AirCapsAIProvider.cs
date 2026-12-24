using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class AirCapsAIRegistration
{
    public static IServiceCollection AddAirCapsAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, AirCapsAIProvider.Id, "https://api.aircaps.com/");
        return services.AddProvider<AirCapsAIProvider>(AirCapsAIProvider.Id);
    }
}

internal sealed class AirCapsAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, ITranscriptionProvider, IChatAudioRoutingProvider, IRealtimeTokenProvider
{
    internal const string Id = "aircapsai";
    private const string AsyncModel = "a5s-async-v1", Live = "aircaps-live-1", Streaming = "a5s-streaming-v1";
    private const string Socket = "wss://api.aircaps.com/v1/realtime";
    private static readonly HashSet<string> Fields = new(StringComparer.Ordinal)
        { "language_code", "speaker_identification", "timing_mode", "accurate_timestamping", "alignment_mode", "smart_format", "large_meeting", "metadata" };

    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct) => StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct);

    public bool IsSpeechModel(string model) => false;
    public bool IsTranscriptionModel(string model) => model == AsyncModel;

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Choose A5S Async v1 for file transcription.", 422);
        var fields = Read(Id, options, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        using var form = new MultipartFormDataContent();
        var body = new JsonObject { ["model"] = AsyncModel };
        foreach (var (name, value) in fields.Where(field => Fields.Contains(field.Key))) body[name] = Copy(value);
        var fallbackLanguage = fields.GetValueOrDefault("language");
        if (!body.ContainsKey("language_code") && (language ?? (fallbackLanguage.ValueKind == JsonValueKind.String ? fallbackLanguage.GetString() : null)) is { Length: > 0 } lang)
            body["language_code"] = lang;
        AddFields(form, body);
        if (fields.TryGetValue("keyterms", out var terms))
        {
            if (terms.ValueKind != JsonValueKind.Array) throw new ProviderRequestException("AirCaps keyterms must be an array.");
            foreach (var term in terms.EnumerateArray())
                if (term.ValueKind == JsonValueKind.String) form.Add(new StringContent(term.GetString()!), "keyterms");
                else throw new ProviderRequestException("AirCaps keyterms must be strings.");
        }
        AddFile(form, "file", audio, mediaType, fileName);

        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(110));
        JsonElement result;
        Dictionary<string, string> safeHeaders;
        string path;
        try
        {
            // Front-load a short wait, then long-poll the exact server-created ID. Never reuse a caller's idempotency key.
            using var upload = new HttpRequestMessage(HttpMethod.Post, "v1/transcribe?wait=10") { Content = form };
            NativeHttp.Bearer(key)(upload.Headers);
            upload.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
            using (var response = await NativeHttp.SendAsync(client, upload, budget.Token))
            {
                result = await NativeHttp.ReadAsync<JsonElement>(response, Json, budget.Token);
                safeHeaders = HttpSpeechAudio.Headers(response, key);
            }
            var id = String(result, "id");
            if (id is null || !Regex.IsMatch(id, @"\Atr_[a-zA-Z0-9_-]{1,61}\z") || id.Contains(key, StringComparison.Ordinal))
                throw new JsonException("AirCaps did not return a valid transcript ID.");
            path = "v1/transcripts/" + id;
            while (String(result, "status") is "queued" or "processing")
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250), budget.Token);
                using var poll = new HttpRequestMessage(HttpMethod.Get, path + "?wait=10");
                NativeHttp.Bearer(key)(poll.Headers);
                using var response = await NativeHttp.SendAsync(client, poll, budget.Token);
                result = await NativeHttp.ReadAsync<JsonElement>(response, Json, budget.Token);
                if (String(result, "id") != id) throw new JsonException("AirCaps returned a different transcript ID.");
                safeHeaders = HttpSpeechAudio.Headers(response, key);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && budget.IsCancellationRequested)
        {
            throw new ProviderRequestException("AirCaps did not complete transcription within the Gateway wait limit.", 504);
        }
        if (String(result, "status") == "error")
            throw new ProviderRequestException("AirCaps could not transcribe the uploaded audio.", 422);
        if (String(result, "status") != "completed" || String(result, "text") is null)
            throw new JsonException("AirCaps did not return a completed transcript.");

        // Capture every result field before deletion. Once captured, attempt bounded cleanup even if the caller disconnects.
        var raw = SafeResult(result, key);
        var cleaned = await DeleteAsync(client, path, key);
        var metadata = HttpFileTranscription.Metadata(Id, raw, safeHeaders);
        var native = Copy(metadata[Id])!.AsObject();
        native["cleanup"] = new JsonObject { ["deleted"] = cleaned };
        metadata[Id] = JsonSerializer.SerializeToElement(native);
        return new() { Text = String(raw, "text")!, Language = String(raw, "language_code"),
            DurationInSeconds = HttpFileTranscription.Number(raw, "audio_duration"),
            Segments = HttpFileTranscription.Timings(raw, "utterances", "text"), ProviderMetadata = metadata,
            Warnings = cleaned ? [] : [new { type = "other", message = "AirCaps transcript deletion could not be confirmed." }],
            Response = new() { ModelId = model, Timestamp = DateTime.UtcNow, Body = raw, Headers = safeHeaders } };
    }

    private static async Task<bool> DeleteAsync(HttpClient client, string path, string key)
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Delete, path);
            NativeHttp.Bearer(key)(request.Headers);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cleanup.Token);
            if (response.StatusCode == HttpStatusCode.NotFound) return true;
            if (!response.IsSuccessStatusCode) return false;
            var result = await NativeHttp.ReadAsync<JsonElement>(response, Json, cleanup.Token);
            return Property(result, "deleted").ValueKind == JsonValueKind.True && String(result, "id") == path[(path.LastIndexOf('/') + 1)..];
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or IOException or OperationCanceledException)
        {
            return false;
        }
    }

    public async Task<RealtimeTokenResponse> CreateRealtimeTokenAsync(string model, RealtimeTokenRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (model is not (Live or Streaming)) throw new ProviderRequestException("Choose an AirCaps realtime transcription model.");
        RealtimeOptions.ValidateNativeConfig(request.SessionConfig);
        var options = RealtimeOptions.Read(request, Id);
        if (options.Any(option => option.Key != "expires_in" || option.Value is not JsonValue expiryOption || !expiryOption.TryGetValue<int>(out var seconds) || seconds != 60))
            throw new ProviderRequestException("AirCaps client tokens use a 60-second lifetime.");
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var result = await NativeHttp.PostAsync<object, JsonElement>(client, "v1/realtime/token", new { expires_in = 60 }, NativeHttp.Bearer(key),
            new Dictionary<string, string>(), Json, ct);
        var token = RealtimeOptions.Required(result, "token", key);
        var expiry = RealtimeOptions.ReadDate(String(result, "expires_at"))?.ToUnixTimeSeconds();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (String(result, "object") != "realtime_token" || !Regex.IsMatch(token, @"\Aaircaps_rt_[A-Za-z0-9_-]{1,1024}\z")
            || token.Contains(key, StringComparison.Ordinal) || expiry is null || expiry <= now || expiry > now + 65)
            throw new JsonException("AirCaps returned an invalid realtime token.");
        return new() { Token = token, ExpiresAt = expiry, Url = Socket };
    }

}
