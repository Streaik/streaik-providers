using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class TranscrevoRegistration
{
    public static IServiceCollection AddTranscrevo(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, TranscrevoProvider.Id, "https://api.transcrevo.com/v1/");
        return services.AddProvider<TranscrevoProvider>(TranscrevoProvider.Id);
    }
}

internal sealed class TranscrevoProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, ITranscriptionProvider, IStreamingTranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "transcrevo";
    private const int MaxPolls = 120;
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "file", "url", "uploadId", "webhookUrl", "stream", "response_format", "timestamp_granularities" };

    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct) => StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct);
    public bool IsSpeechModel(string model) => false;
    public bool IsTranscriptionModel(string model) => model == "trv-1";
    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct) => HttpFileTranscription.StreamAsync(this, request, headers, ct);

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Unknown Transcrevo model.", 422);
        var fields = NativeMediaOptions.Read(Id, options, Controls, legacyMetadata: true);
        if (fields.Keys.Any(k => k.Equals("reuseIfIdentical", StringComparison.OrdinalIgnoreCase)))
            throw new ProviderRequestException("Transcrevo reuse is incompatible with automatic deletion.", 422);
        var body = fields.Where(p => p.Key is "language" or "speakers" or "glossary" or "metadata" or "externalId" or "priority" or "retentionDays")
            .ToDictionary();
        if (!string.IsNullOrWhiteSpace(language)) NativeMediaOptions.Set(body, "language", language);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var content = new StreamContent(audio);
        content.Headers.ContentType = new("application/octet-stream");
        using var upload = await SendAsync(client, HttpMethod.Post, "uploads", content, "Bearer", key, headers, ct);
        var uploadId = ResourceId(await DataAsync(upload, ct));
        NativeMediaOptions.Set(body, "uploadId", uploadId);
        var (data, owned) = await CreateAsync(client, key, uploadId, body, headers, ct);
        var id = ResourceId(data);
        var path = $"transcripts/{id}";
        var terminal = false;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromHours(1));
        try
        {
            var responseHeaders = new Dictionary<string, string>();
            for (var poll = 0; ; poll++)
            {
                var status = String(data, "status");
                terminal = status is "done" or "failed" or "canceled";
                budget.Token.ThrowIfCancellationRequested();
                if (status == "done") return Result(data, model, key, responseHeaders);
                if (terminal)
                {
                    var error = Property(data, "error");
                    var reason = ProviderErrorText.Sanitize(String(error, "message") ?? String(error, "code") ?? status!, [key]);
                    throw new UpstreamHttpException(HttpStatusCode.BadGateway, $"Transcrevo {status}: {reason}");
                }
                if (status != "processing") throw new JsonException("Unknown Transcrevo transcript status.");
                if (poll == MaxPolls) throw new TimeoutException("Transcrevo polling limit reached.");
                using var response = await SendAsync(client, HttpMethod.Get, path + "?wait=30", null, "Bearer", key, headers, budget.Token);
                data = await DataAsync(response, budget.Token);
                if (ResourceId(data) != id) throw new JsonException("Mismatched Transcrevo transcript.");
                responseHeaders = NativeHttp.SafeResponseMetadataHeaders(response);
                if (String(data, "status") == "processing" && poll + 1 < MaxPolls && response.Headers.RetryAfter is { } retry)
                {
                    var delay = retry.Delta ?? retry.Date - DateTimeOffset.UtcNow;
                    if (delay > TimeSpan.Zero) await Task.Delay(delay.Value, budget.Token);
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && budget.IsCancellationRequested)
        {
            throw new TimeoutException("Transcrevo polling deadline exceeded.");
        }
        finally
        {
            if (owned) await CleanupAsync(client, path, key, terminal, headers);
        }
    }

    private static async Task<(JsonElement Data, bool Owned)> CreateAsync(HttpClient client, string key, string uploadId,
        Dictionary<string, JsonElement> body, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        // Once sent, finish reading the ID even if the caller disconnects, so we can cancel the job.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            using var request = NativeHttp.Post("transcripts", body, h =>
            {
                h.Authorization = new("Bearer", key);
                h.Add("Idempotency-Key", uploadId);
            }, headers, Json, "application/json");
            try
            {
                using var response = await NativeHttp.SendAsync(client, request, deadline.Token);
                // 200 can refer to an existing account transcript. Never mutate it.
                return (await DataAsync(response, deadline.Token), response.StatusCode == HttpStatusCode.Created);
            }
            catch (HttpRequestException ex) when (attempt == 0 && ex.StatusCode is null or HttpStatusCode.BadGateway
                or HttpStatusCode.InternalServerError or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
            }
        }
    }

    private static async Task CleanupAsync(HttpClient client, string path, string key, bool terminal, IReadOnlyDictionary<string, string> headers)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        try
        {
            if (!terminal)
            {
                try
                {
                    using var cancel = await SendAsync(client, HttpMethod.Post, path + "/cancel", null, "Bearer", key, headers, ct);
                }
                catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
                {
                    // The run finished while cancellation was in flight. Capture its final state before erasure.
                    using var final = await SendAsync(client, HttpMethod.Get, path + "?wait=30", null, "Bearer", key, headers, ct);
                    var data = await DataAsync(final, ct);
                    if (path != "transcripts/" + ResourceId(data) || String(data, "status") is not ("done" or "failed" or "canceled")) return;
                }
            }
            using var deleted = await SendAsync(client, HttpMethod.Delete, path, null, "Bearer", key, headers, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or JsonException)
        {
            // Cleanup is best effort; never replace the billed result or the original failure.
        }
    }

    private static async Task<JsonElement> DataAsync(HttpResponseMessage response, CancellationToken ct)
        => Property(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), "data");

    private static string ResourceId(JsonElement data) => String(data, "id") is { Length: > 0 and <= 36 } id
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ? id : throw new JsonException("Invalid Transcrevo resource ID.");

    private static TranscriptionResponse Result(JsonElement data, string model, string key, Dictionary<string, string> headers)
    {
        var fields = ToObject(NativeMediaOptions.SafeResult(data, key));
        fields.Remove("currency");
        var raw = JsonSerializer.SerializeToElement(fields, Json);
        var metadata = HttpFileTranscription.Metadata(Id, raw, headers);
        if (Property(raw, "cost") is { ValueKind: JsonValueKind.Number } cost && cost.TryGetDecimal(out var cents) && cents >= 0)
            metadata["gateway"] = ReportedProviderCost.Gateway(default, cents / 100m);
        var words = HttpFileTranscription.Timings(raw, "words", "text").ToArray();
        var segments = HttpFileTranscription.Timings(raw, "utterances", "text").ToArray();
        return new()
        {
            Text = String(raw, "text") ?? throw new JsonException("Missing Transcrevo transcript text."), Language = String(raw, "language"),
            DurationInSeconds = HttpFileTranscription.Number(raw, "durationSeconds"), Words = words, Segments = segments.Length > 0 ? segments : words,
            Usage = NativeUsage(raw) ?? UsageCounts(raw, "durationSeconds", "cost"), ProviderMetadata = metadata,
            Response = new() { ModelId = model, Body = raw, Headers = headers, Timestamp = DateTime.UtcNow }
        };
    }
}
