using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

// Host-only upload primitives. The upload receipt is opaque and must never become Gateway response metadata.
public interface IRucherioOperations
{
    Task<HttpResponseMessage> CreateUploadAsync(string fileName, string contentType, long sizeBytes, CancellationToken ct);
    Task PutUploadAsync(string signedUrl, Stream audio, string contentType, CancellationToken ct);
}

public static class RucherioRegistration
{
    public static IServiceCollection AddRucherio(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, RucherioProvider.Id, "https://api.rucherio.com/v1/");
        PublicMediaDelivery.AddClient(services, RucherioProvider.Storage);
        services.AddScoped<IRucherioOperations>(sp => sp.GetRequiredService<RucherioProvider>());
        return services.AddProvider<RucherioProvider>(RucherioProvider.Id, "Idempotency-Key");
    }
}

internal sealed class RucherioProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, ITranscriptionProvider, IChatAudioRoutingProvider, IRucherioOperations
{
    internal const string Id = "rucherio", Storage = "rucherio-storage";
    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct)
        => StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct);
    public bool IsSpeechModel(string model) => false;
    public bool IsTranscriptionModel(string model) => model is "swift-1" or "standard-1";

    public async Task<HttpResponseMessage> CreateUploadAsync(string fileName, string contentType, long sizeBytes, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(fileName) || sizeBytes <= 0 || !MediaTypeHeaderValue.TryParse(contentType, out _))
            throw new ProviderRequestException("Invalid Rucherio upload metadata.");
        using var api = clients.CreateClient(Id);
        using var request = new HttpRequestMessage(HttpMethod.Post, "uploads")
        {
            Content = JsonContent.Create(new { filename = fileName, content_type = contentType, size_bytes = sizeBytes })
        };
        NativeHttp.Bearer(RequiredKey(credentials, Id))(request.Headers);
        return await NativeHttp.SendAsync(api, request, ct);
    }

    // Never use a URL from Gateway options, or forward any caller/API headers to storage.
    public async Task PutUploadAsync(string signedUrl, Stream audio, string contentType, CancellationToken ct)
    {
        using var storage = clients.CreateClient(Storage);
        using var request = new HttpRequestMessage(HttpMethod.Put, PublicMediaDelivery.RequirePublicHttpsUri(signedUrl))
        { Content = new StreamContent(audio) };
        request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        using var response = await storage.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) throw new IOException("Rucherio storage upload failed.");
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Unknown Rucherio model.", 404);
        if (!audio.CanSeek || audio.Length != 0)
            throw new ProviderRequestException("Rucherio local upload is unavailable. Supply a hosted HTTPS audio URL or an existing upload_id.", 422);
        var body = NativeMediaOptions.Read(Id, options, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "model" });
        if (body.Keys.Any(k => k is not ("audio_url" or "upload_id" or "diarize" or "language"))
            || body.TryGetValue("diarize", out var diarize) && diarize.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new ProviderRequestException("Unsupported Rucherio transcription settings.");
        if (body.ContainsKey("audio_url") == body.ContainsKey("upload_id"))
            throw new ProviderRequestException("Supply exactly one Rucherio audio_url or upload_id.");
        var url = NativeMediaOptions.StringOption(body, "audio_url");
        if (body.ContainsKey("audio_url") ? !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.UserInfo.Length != 0
            : string.IsNullOrWhiteSpace(NativeMediaOptions.StringOption(body, "upload_id")))
            throw new ProviderRequestException("Invalid Rucherio source.");
        NativeMediaOptions.Set(body, "model", model);
        if (!string.IsNullOrWhiteSpace(language)) NativeMediaOptions.Set(body, "language", language);
        var outbound = new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase);
        outbound.TryAdd("Idempotency-Key", Guid.NewGuid().ToString());
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        var (job, _) = await NativeHttp.PostJsonAsync(client, "transcriptions", body, NativeHttp.Bearer(key), outbound, Json, deadline.Token);
        var result = await PollAsync(client, key, job, deadline.Token);
        var safe = NativeMediaOptions.SafeResult(result, key, url);
        var cost = ReportedProviderCost.Amount(Property(safe, "cost_usd"));
        return new()
        {
            Text = String(safe, "text") ?? throw new JsonException("Missing Rucherio transcript."),
            DurationInSeconds = safe.GetProperty("duration_s").GetDouble(), Language = String(safe, "language"),
            Segments = Array(Property(safe, "segments")).Select(item => new TranscriptionSegment
            {
                StartSecond = item.GetProperty("start").GetDouble(), EndSecond = item.GetProperty("end").GetDouble(),
                Text = String(item, "text") ?? throw new JsonException("Missing Rucherio segment text.")
            }).ToArray(),
            Usage = UsageCounts(safe, "duration_s", "billable_s"),
            ProviderMetadata = ReportedProviderCost.Attach(NativeMediaOptions.Metadata(Id, safe), cost),
            Response = new() { ModelId = model, Body = safe, Timestamp = DateTime.UtcNow }
        };
    }

    private static async Task<JsonElement> PollAsync(HttpClient client, string key, JsonElement job, CancellationToken ct)
    {
        const int maxPolls = 300;
        if (String(job, "id") is not { Length: > 0 } id || id is "." or "..") throw new JsonException("Invalid Rucherio job ID.");
        var path = "transcriptions/" + Uri.EscapeDataString(id);
        for (var poll = 0; ; poll++)
        {
            ct.ThrowIfCancellationRequested();
            if (String(job, "id") != id) throw new JsonException("Rucherio returned a different job ID.");
            switch (String(job, "status"))
            {
                case "completed": return job;
                case "queued": break;
                default: throw new IOException("Unrecognized Rucherio job state; polling stopped.");
            }
            if (poll >= maxPolls) throw new TimeoutException("Rucherio polling limit reached.");
            if (poll > 0) await Task.Delay(TimeSpan.FromSeconds(3), ct);
            job = await NativeHttp.GetAsync<JsonElement>(client, path, NativeHttp.Bearer(key), ct);
        }
    }
}
