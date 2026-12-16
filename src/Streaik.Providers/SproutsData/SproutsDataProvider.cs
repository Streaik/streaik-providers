using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.SproutsData;

public static class SproutsDataRegistration
{
    public static IServiceCollection AddSproutsData(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SproutsDataProvider.Id, "https://api.sproutsdata.ai/");
        return services.AddProvider<SproutsDataProvider>(SproutsDataProvider.Id, "Last-Event-ID");
    }
}

internal sealed partial class SproutsDataProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "sproutsdata";
    internal const string RunTool = "sproutsdata_run";
    internal const string ReceiptPrefix = "sproutsdata-run-";
    private const string ModelId = "agent-run";
    private const string RunsPath = "v1/agents/runs";
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(10);

    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct) => StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct);

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await foreach (var part in RunAsync(request, headers, false, ct))
        {
            if (part is ResponseCompleted { Response: { } done }) return done;
            if (part is ResponseFailed { Response: { } failed }) return failed;
            if (part is ResponseIncompleteEvent { Response: { } incomplete }) return incomplete;
        }
        throw new IOException("SproutsData did not return a terminal response.");
    }

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => RunAsync(request, headers, true, ct);

    private async IAsyncEnumerable<ResponseStreamPart> RunAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        bool stream, [EnumeratorCancellation] CancellationToken ct)
    {
        var plan = Prepare(request, headers, stream);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var wire = new AgentResponses(ModelId, Id);
        if (plan.Operation == "list")
        {
            var list = await ReadAsync(client, key, PagePath(RunsPath, plan.Cursor, plan.Limit), ct);
            if (stream) yield return wire.Created();
            foreach (var part in Emit(wire, Activity("sproutsdata_list_runs", list, new { cursor = plan.Cursor, limit = plan.Limit }), stream)) yield return part;
            yield return wire.Finished(new { next_cursor = String(list, "next_cursor"), list });
            yield break;
        }

        if (plan.Operation == "results")
        {
            var run = new Run(plan.RunId!, plan.EventId, null);
            var page = await ReadAsync(client, key, PagePath(run.Path + "/results", plan.Cursor, plan.Limit), ct);
            run.NextCursor = String(page, "next_cursor");
            if (stream) yield return wire.Created();
            foreach (var part in Emit(wire, run.Receipt(), stream)) yield return part;
            foreach (var part in Emit(wire, run.Results(page, plan.Cursor, plan.Limit), stream)) yield return part;
            yield return wire.Finished(run.Metadata(results: page));
            yield break;
        }

        var snapshot = plan.RunId is not { } id ? await StartAsync(client, key, plan.Body, ct)
            : await ReadRunAsync(client, key, id, ct, cancel: plan.Operation == "cancel");
        var state = new Run(String(snapshot, "run_id")!, plan.EventId, snapshot);
        if (stream) yield return wire.Created();
        if (plan.Operation != "run")
        {
            foreach (var part in Emit(wire, state.Receipt(), stream)) yield return part;
            yield return wire.Finished(state.Metadata());
            yield break;
        }

        // Publish the run handle before waiting. A disconnected client can reattach without starting another run.
        if (stream)
        {
            foreach (var part in wire.Tool(state.Receipt())) yield return part;
            yield return wire.InProgress(state.Metadata());
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(30));
        var token = deadline.Token;
        if (stream && (state.IsActive || state.EventId is not null))
        {
            await foreach (var frame in FollowEventsAsync(client, key, state, token))
                yield return wire.InProgress(state.Metadata(new { type = frame.Event, id = frame.Id, data = frame.Data }));
        }
        if (stream || plan.RunId is null || !state.IsActive || await WaitAsync(PollInterval, token))
            await PollAsync(client, key, state, token);

        JsonElement? results = null;
        if (state.Status == "completed" && !token.IsCancellationRequested)
        {
            // Re-read from the start on completion: the run may have filled additional columns.
            results = await FollowReadAsync(t => ReadAsync(client, key, PagePath(state.Path + "/results", null, plan.Limit), t), token);
            state.NextCursor = String(results ?? default, "next_cursor");
        }
        ct.ThrowIfCancellationRequested();

        if (!stream || state.EventId != plan.EventId || !state.Snapshot.Equals(snapshot) || state.NextCursor is not null)
            foreach (var part in Emit(wire, state.Receipt(), stream)) yield return part;

        if (results is { } pageResult)
            foreach (var part in Emit(wire, state.Results(pageResult, null, plan.Limit), stream)) yield return part;
        if (String(state.Snapshot ?? default, "summary") is { Length: > 0 } summary)
        {
            if (stream) foreach (var part in wire.Text(summary)) yield return part;
            else wire.Add(wire.Message(summary));
        }

        if (state.Status is "failed" or "cancelled")
            yield return wire.Failed(state.Metadata(), String(state.Snapshot ?? default, "error") ?? state.Error ?? $"SproutsData run {state.Status}.");
        else if (state.Error is { } error && state.IsActive)
            yield return wire.Failed(state.Metadata(), error);
        else if (token.IsCancellationRequested)
        {
            var response = wire.Result("incomplete", state.Metadata());
            response.IncompleteDetails = Element(new { reason = "wait_timeout" });
            yield return wire.Incomplete(response);
        }
        else yield return wire.Finished(state.Metadata(results: results));
    }

    private static async Task PollAsync(HttpClient client, string key, Run run, CancellationToken ct)
    {
        // The first read is immediate; poll at the documented cadence while the run is active.
        while (run.IsActive && !ct.IsCancellationRequested)
        {
            var snapshot = await FollowReadAsync(t => ReadRunAsync(client, key, run.Id, t), ct);
            if (snapshot is null) break;
            run.Snapshot = snapshot;
            if (run.IsActive && run.Error is null && await WaitAsync(PollInterval, ct)) continue;
            break;
        }
    }

    private static IEnumerable<ResponseStreamPart> Emit(AgentResponses wire, ResponseMcpCallItem tool, bool stream)
    {
        if (stream) foreach (var part in wire.Tool(tool)) yield return part;
        else wire.Add(tool);
    }

    private sealed class Run(string id, string? eventId, JsonElement? snapshot)
    {
        internal string Id { get; } = id;
        internal string Path { get; } = $"{RunsPath}/{Uri.EscapeDataString(id)}";
        internal JsonElement? Snapshot { get; set; } = snapshot;
        internal string? EventId { get; set; } = eventId;
        internal string? NextCursor { get; set; }
        internal string? Error { get; set; }
        internal string? Status => Snapshot is not { } raw ? null : String(raw, "status") switch
        {
            "running" => "running", "completed" => "completed", "failed" => "failed", "cancelled" => "cancelled", _ => "pending"
        };
        internal bool IsActive => Status is "pending" or "running";
        internal object Metadata(object? frame = null, JsonElement? results = null) => new { run_id = Id, status = Status, last_event_id = EventId,
            next_cursor = NextCursor, run = Snapshot, @event = frame, results };
        internal ResponseMcpCallItem Receipt() => AgentWireMetadata.Activity(SproutsDataProvider.Id, $"{ReceiptPrefix}{Guid.NewGuid():N}", RunTool,
            Element(Metadata()), new { run_id = Id });
        internal ResponseMcpCallItem Results(JsonElement page, string? cursor, int? limit) => Activity("sproutsdata_results", page, new { run_id = Id, cursor, limit });
    }

    private static ResponseMcpCallItem Activity(string name, JsonElement payload, object arguments)
        => AgentWireMetadata.Activity(Id, $"{name}-{Guid.NewGuid():N}", name, payload, arguments);

    private static JsonElement Element<T>(T value) => JsonSerializer.SerializeToElement(value, Json);
    private static JsonElement Safe(JsonElement value, string key) => NativeMediaOptions.SafeResult(AgentWireMetadata.Safe(value), key);
}
