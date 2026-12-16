using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Hyperresearch;

public static class HyperresearchRegistration
{
    public static IServiceCollection AddHyperresearch(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, HyperresearchProvider.Id, "https://api.hyperresearch.ai/");
        return services.AddProvider<HyperresearchProvider>(HyperresearchProvider.Id, "Idempotency-Key", "Last-Event-ID");
    }
}

internal sealed partial class HyperresearchProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "hyperresearch";
    internal const string ReceiptPrefix = "hyperresearch-run-";
    internal const string RunTool = "hyperresearch_run";
    private const string RunsPath = "v1/runs";
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(30);
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase) { "model", "stream" };

    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct) => StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct);

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await foreach (var part in RunAsync(request, headers, false, ct))
        {
            if (part is ResponseCompleted { Response: { } done }) return done;
            if (part is ResponseFailed { Response: { } failed }) return failed;
            if (part is ResponseIncompleteEvent { Response: { } incomplete }) return incomplete;
        }
        throw new IOException("Hyperresearch did not return a terminal response.");
    }

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => RunAsync(request, headers, true, ct);

    private async IAsyncEnumerable<ResponseStreamPart> RunAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        bool stream, [EnumeratorCancellation] CancellationToken ct)
    {
        var plan = Prepare(request, headers);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(30));
        var token = deadline.Token;

        var snapshot = plan.RunId is { } existing
            ? await GetRunAsync(client, key, existing, token)
            : await PostAsync(client, key, RunsPath, plan.Options, plan.IdempotencyKey, token);
        var runId = String(snapshot, "id");
        if (!ValidId(runId)) throw new JsonException("Hyperresearch returned an invalid run ID.");
        var nativeTier = String(snapshot, "tier");
        if (nativeTier is not null && nativeTier != plan.Tier)
            throw new ProviderRequestException("Use the original Hyperresearch tier to access this run.", 422);

        if (plan.Reply is { Action: "accept" } reply && String(snapshot, "status") == "clarifying"
            && ClarificationRound(snapshot) == reply.Round)
        {
            var body = ClarifyBody(snapshot, reply, plan.Options);
            snapshot = await PostAsync(client, key, $"{RunsPath}/{runId}/clarify", body, null, token);
            if (String(snapshot, "id") != runId) throw new JsonException("Hyperresearch returned a different run ID.");
        }

        snapshot = Safe(snapshot, key);
        var run = new Run(runId!, snapshot, plan.Cursor);
        var wire = new AgentResponses(plan.Tier, Id);
        if (stream)
        {
            yield return wire.Created();
            foreach (var part in wire.Tool(RunReceipt(run))) yield return part;
            yield return wire.InProgress(run.Metadata());
        }

        if (plan.Reply?.Action is not ("cancel" or "decline"))
        {
            if (stream)
            {
                // A reattached run may have settled while the client was disconnected.
                var replaySettled = plan.RunId is not null && plan.Reply is null && run.Status is "done" or "failed" or "aborted";
                await foreach (var progress in WatchAsync(client, key, run, wire, replaySettled, token)) yield return progress;
            }
            else
                await PollAsync(client, key, run, token);
        }
        ct.ThrowIfCancellationRequested();

        if (!stream) wire.Add(RunReceipt(run));
        else if (run.Cursor != plan.Cursor || !JsonElement.DeepEquals(run.Snapshot, snapshot))
            foreach (var part in wire.Tool(RunReceipt(run))) yield return part;

        if (run.Status == "done" && !token.IsCancellationRequested)
        {
            var result = Safe(await NativeHttp.GetAsync<JsonElement>(client, $"{RunsPath}/{run.Id}/result", NativeHttp.Bearer(key), token), key);
            var resultItem = AgentWireMetadata.Activity(Id, $"hyperresearch-result-{Guid.NewGuid():N}", "hyperresearch_result", result,
                new { run_id = run.Id });
            if (stream)
            {
                foreach (var part in wire.Tool(resultItem)) yield return part;
                if (String(result, "report_markdown") is { Length: > 0 } report)
                    foreach (var part in wire.Text(report)) yield return part;
            }
            else
            {
                wire.Add(resultItem);
                if (String(result, "report_markdown") is { Length: > 0 } report) wire.Add(wire.Message(report));
            }
            yield return wire.Finished(run.Metadata(result));
        }
        else if (run.Status is "failed" or "aborted")
            yield return wire.Failed(run.Metadata(), String(run.Snapshot, "failure_reason") ?? run.TerminalError ?? $"Hyperresearch run {run.Status}.");
        else
        {
            var declined = plan.Reply?.Action is "cancel" or "decline";
            var form = run.Status == "clarifying" && !declined ? ClarificationForm(run) : null;
            if (form is not null)
            {
                if (stream) foreach (var part in wire.Function(form)) yield return part;
                else wire.Add(form);
            }
            var result = wire.Result("incomplete", run.Metadata());
            result.IncompleteDetails = Element(new { reason = declined ? "input_declined" : run.Status == "clarifying" ? "input_required"
                : token.IsCancellationRequested ? "wait_timeout" : run.Status ?? "unknown_status" });
            yield return wire.Incomplete(result);
        }
    }

    private static async Task PollAsync(HttpClient client, string key, Run run, CancellationToken ct)
    {
        try
        {
            // Take an initial status snapshot immediately; subsequent reads are spaced out.
            while (run.IsActive)
            {
                var delay = await RefreshAsync(client, key, run, ct);
                if (run.IsActive) await Task.Delay(delay ?? PollInterval, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private static async Task<JsonElement> GetRunAsync(HttpClient client, string key, string runId, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{RunsPath}/{runId}");
        request.Headers.Authorization = new("Bearer", key);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (Transient(response.StatusCode)) throw new TemporaryReadException(response.StatusCode, RetryAfter(response));
        await NativeHttp.EnsureSuccessAsync(response, request, client.DefaultRequestHeaders, ct, ErrorText);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        if (String(raw, "id") != runId) throw new JsonException("Hyperresearch returned a different run ID.");
        return raw;
    }

    private static async Task<JsonElement> PostAsync(HttpClient client, string key, string path, Dictionary<string, JsonElement> body,
        string? idempotencyKey, CancellationToken ct)
    {
        Dictionary<string, string> headers = idempotencyKey is null ? [] : new() { ["Idempotency-Key"] = idempotencyKey };
        using var request = NativeHttp.Post(path, body, NativeHttp.Bearer(key), headers, Json, "application/json");
        using var response = await NativeHttp.SendAsync(client, request, ct, ErrorText);
        return await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
    }

    private static string? ErrorText(JsonElement raw)
    {
        var error = Property(raw, "error");
        if (String(error, "code") is not { } code) return null;
        var requestId = String(error, "request_id");
        var price = Property(error, "price_cents");
        if (price.ValueKind != JsonValueKind.Number) price = Property(raw, "price_cents");
        var quote = code == "price_changed" && price.ValueKind == JsonValueKind.Number ? $"; price_cents: {price.GetRawText()}" : "";
        return $"Hyperresearch: {code}{quote}" + (requestId is null ? "" : $" (request {requestId})");
    }

    private static ResponseMcpCallItem RunReceipt(Run run) => AgentWireMetadata.Activity(Id, $"{ReceiptPrefix}{Guid.NewGuid():N}", RunTool,
        Element(run.Metadata()), new { run_id = run.Id });

    private sealed class Run(string id, JsonElement snapshot, string? cursor)
    {
        internal string Id { get; } = id;
        internal JsonElement Snapshot { get; set; } = snapshot;
        internal string? Cursor { get; set; } = cursor;
        internal string? TerminalError { get; set; }
        internal string? Status => String(Snapshot, "status");
        internal bool IsActive => Status is "queued" or "running" || Status == "blocked" &&
            (Present(Property(Snapshot, "wait_reason")) || Present(Property(Snapshot, "recovering")));
        internal object Metadata(JsonElement? result = null, object? nativeEvent = null)
            => new { run_id = Id, status = Status, last_event_id = Cursor, run = Snapshot, result, @event = nativeEvent };
    }

    private static bool Present(JsonElement value) => value.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);
    private static bool ValidId(string? id) => id is { Length: >= 3 and <= 64 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
    private static JsonElement Element<T>(T value) => JsonSerializer.SerializeToElement(value, Json);
    private static JsonElement Safe(JsonElement value, string key) => NativeMediaOptions.SafeResult(AgentWireMetadata.Safe(value), key);
}
