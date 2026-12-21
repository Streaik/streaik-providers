using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class KiosapiRegistration
{
    public static IServiceCollection AddKiosapi(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, KiosapiProvider.Id, "https://api.kiosapi.id/v1/");
        return services.AddProvider<KiosapiProvider>(KiosapiProvider.Id);
    }
}

internal sealed class KiosapiProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "kiosapi";
    internal const string ReceiptPrefix = "kiosapi-";
    internal const string ReceiptTool = "kiosapi_thread";
    private static readonly HashSet<string> TransportFields = new(StringComparer.OrdinalIgnoreCase)
        { "agent_id", "model", "stream", "authorization", "api-key", "api_key", "apiKey", "x-api-key", "headers" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var root = await SendAsync(client, key, HttpMethod.Get, "agents", null, ct);
        if (Property(root, "agents") is not { ValueKind: JsonValueKind.Array } agents)
            throw new JsonException("Kiosapi did not return an agents array.");
        foreach (var agent in agents.EnumerateArray())
        {
            var id = Required(agent, "id");
            yield return new() { Id = id, Name = String(agent, "name") ?? id, Type = "language", OwnedBy = "Kiosapi",
                Description = String(agent, "system_prompt"), Tags = ["agent"] };
        }
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var turn = await RunAsync(request, ct);
        var wire = new AgentResponses(request.Model!, Id, Required(turn.Run, "id"));
        wire.Add(turn.Receipt);
        if (turn.Text is { } text) wire.Add(wire.Message(text));
        foreach (var call in turn.Calls) wire.Add(call);
        return turn.Error is { } error ? wire.Failed(turn.Metadata, error).Response! : wire.Complete(turn.Metadata);
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var turn = await RunAsync(request, ct);
        var wire = new AgentResponses(request.Model!, Id, Required(turn.Run, "id"));
        yield return wire.Created();
        foreach (var part in wire.Tool(turn.Receipt)) yield return part;
        if (turn.Text is { } text)
            foreach (var part in wire.Text(text)) yield return part;
        foreach (var call in turn.Calls)
            foreach (var part in wire.Function(call)) yield return part;
        yield return turn.Error is { } error ? wire.Failed(turn.Metadata, error) : wire.Finished(turn.Metadata);
    }

    private async Task<Turn> RunAsync(ResponseRequest request, CancellationToken ct)
    {
        var agent = request.Model ?? throw new ProviderRequestException("Kiosapi requires an agent ID as the model.");
        var agentPath = Segment(agent);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var properties = request.AdditionalProperties;
        // The metadata returned by a previous turn may be replayed as-is, separate from native run options.
        var metadataRun = properties?.TryGetValue("providerMetadata", out var metadata) == true
            ? Property(Property(metadata, Id), "run") : default;
        var replayedMetadata = String(metadataRun, "id") is not null && String(metadataRun, "thread_id") is not null
            && String(metadataRun, "agent_id") is not null && String(metadataRun, "status") is not null;
        var options = NativeMediaOptions.Read(Id, properties?.Where(pair => pair.Key is Id or "providerOptions" or "providerMetadata")
            .ToDictionary(), TransportFields, legacyMetadata: !replayedMetadata);
        var replay = AgentWireMetadata.Receipt(request, Id, ReceiptTool, ReceiptPrefix, "thread_id");
        if (replay.ValueKind == JsonValueKind.Undefined && replayedMetadata) replay = metadataRun;
        if (String(replay, "agent_id") is { } previousAgent && previousAgent != agent)
            throw new ProviderRequestException("Kiosapi thread belongs to a different agent.");

        var explicitThread = Option("thread_id");
        var explicitRun = Option("run_id");
        var receiptThread = String(replay, "thread_id");
        var threadId = explicitThread ?? receiptThread;
        var resume = explicitRun ?? (threadId == receiptThread && String(replay, "status") == "requires_action" ? String(replay, "id") : null);
        if (resume is not null && threadId is null) throw new ProviderRequestException("Kiosapi run_id requires thread_id.");

        var results = ClientResults(request);
        JsonElement? thread = null;
        JsonElement run;
        string runId;
        if (resume is not null)
        {
            runId = resume;
            run = await GetRunAsync(ct);
            ValidateRun(run, agent, threadId!, runId);
            if (String(run, "status") == "requires_action")
            {
                var ids = PendingCalls(run).Select(call => Required(call, "id")).ToArray();
                var matching = ids.Count(results.ContainsKey);
                if (matching > 0 && matching != ids.Length)
                    throw new ProviderRequestException("Kiosapi requires results for every pending tool call in one request.");
                if (matching > 0)
                    run = await SendAsync(client, key, HttpMethod.Post, $"runs/{Segment(runId)}/tool_outputs",
                        new { outputs = ids.Select(id => new { tool_call_id = id, output = results[id] }).ToArray() }, ct);
            }
            else if (results.Count > 0 && explicitRun is not null && String(run, "status") is not ("queued" or "running"))
                throw new ProviderRequestException("Kiosapi run is not waiting for tool outputs.");
        }
        else
        {
            var body = ObjectOption(options, "run");
            foreach (var (name, value) in options)
                if (name is not ("thread" or "run" or "thread_id" or "run_id" or "idempotency_key")) body[name] = value;
            if (!body.ContainsKey("input")) NativeMediaOptions.Set(body, "input", LatestUserText(request));
            if (results.Count > 0) throw new ProviderRequestException("Kiosapi tool results require a pending run.");
            var idempotency = Option("idempotency_key");
            if (idempotency is not null && idempotency.Any(char.IsControl)) throw new ProviderRequestException("Invalid Kiosapi idempotency key.");
            if (threadId is null)
            {
                thread = await SendAsync(client, key, HttpMethod.Post, $"agents/{agentPath}/threads", ObjectOption(options, "thread"), ct);
                threadId = Required(thread.Value, "id");
                if (String(thread.Value, "agent_id") is { } threadAgent && threadAgent != agent)
                    throw new JsonException("Kiosapi returned a thread for a different agent.");
            }
            run = await SendAsync(client, key, HttpMethod.Post, $"threads/{Segment(threadId)}/runs", body, ct, idempotency);
            runId = Required(run, "id");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(11));
        try
        {
            while (true)
            {
                ValidateRun(run, agent, threadId!, runId);
                if (String(run, "status") is not ("queued" or "running")) break;
                await Task.Delay(TimeSpan.FromSeconds(1), timeout.Token);
                run = await GetRunAsync(timeout.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested)
        { throw new TimeoutException("Timed out waiting for the Kiosapi run."); }

        var status = Required(run, "status");
        var receipt = AgentWireMetadata.Activity(Id, ReceiptPrefix + runId, ReceiptTool, run, new { agent_id = agent });
        return status switch
        {
            "succeeded" => new(run, thread, receipt, String(run, "output") ?? throw new JsonException("Kiosapi run is missing output."), [], null),
            "requires_action" => new(run, thread, receipt, null, PendingCalls(run).Select(Function).ToArray(), null),
            "failed" or "expired" or "cancelled" => new(run, thread, receipt, null, [], String(run, "error") ?? $"Kiosapi run {status}."),
            _ => throw new JsonException("Kiosapi returned an unknown run status.")
        };

        Task<JsonElement> GetRunAsync(CancellationToken token) => SendAsync(client, key, HttpMethod.Get, $"runs/{Segment(runId)}", null, token);
        string? Option(string name) => options.TryGetValue(name, out var value) && value.ValueKind != JsonValueKind.Null
            ? value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString()
                : throw new ProviderRequestException($"Kiosapi {name} must be a nonempty string.") : null;
    }

    private sealed record Turn(JsonElement Run, JsonElement? Thread, ResponseMcpCallItem Receipt, string? Text, ResponseFunctionCallItem[] Calls, string? Error)
    {
        internal object Metadata => new { run = Run, thread = Thread };
    }

    private static Dictionary<string, JsonElement> ObjectOption(Dictionary<string, JsonElement> options, string name)
    {
        if (!options.TryGetValue(name, out var value)) return new(StringComparer.Ordinal);
        if (value.ValueKind != JsonValueKind.Object) throw new ProviderRequestException($"Kiosapi {name} must be an object.");
        return value.EnumerateObject().Where(field => !TransportFields.Contains(field.Name)).ToDictionary(field => field.Name, field => field.Value);
    }

    private static string LatestUserText(ResponseRequest request)
    {
        var latest = request.Input?.Items?.OfType<ResponseInputMessage>().LastOrDefault(message => message.Role == ResponseRole.User);
        var text = latest?.Content.Text ?? (latest is null ? request.Input?.Text : string.Join('\n', (latest.Content.Parts ?? [])
            .Select(part => part is InputTextPart value ? value.Text : throw new ProviderRequestException("Kiosapi accepts text or native run input.", 422))));
        return !string.IsNullOrWhiteSpace(text) ? text : throw new ProviderRequestException("Kiosapi requires a user message or native run input.");
    }

    private static Dictionary<string, string> ClientResults(ResponseRequest request)
    {
        var results = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in (request.Input?.Items ?? []).Reverse())
        {
            if (item is ResponseInputMessage { Role: ResponseRole.User }) break;
            if (item is not ResponseFunctionCallOutputItem { CallId: { Length: > 0 } id } output || id.StartsWith(ReceiptPrefix, StringComparison.Ordinal)) continue;
            var native = Property(JsonSerializer.SerializeToElement<ResponseInputItem>(output, ResponseJson.Default), "output");
            if (native.ValueKind == JsonValueKind.Undefined) continue;
            var value = native.ValueKind == JsonValueKind.String ? native.GetString()! : native.GetRawText();
            if (!results.TryAdd(id, value) && results[id] != value)
                throw new ProviderRequestException("Conflicting results for a Kiosapi tool call.");
        }
        return results;
    }

    private static JsonElement[] PendingCalls(JsonElement run)
    {
        var calls = Array(Property(run, "pending_tool_calls")).ToArray();
        if (calls.Length == 0 || calls.Select(call => Required(call, "id")).Distinct(StringComparer.Ordinal).Count() != calls.Length)
            throw new JsonException("Kiosapi returned missing or duplicate pending tool calls.");
        return calls;
    }

    private static ResponseFunctionCallItem Function(JsonElement call)
    {
        var id = Required(call, "id");
        var args = Required(call, "arguments");
        using var document = JsonDocument.Parse(args);
        return new() { Id = id, CallId = id, Name = Required(call, "name"), Arguments = args, Status = "completed" };
    }

    private static void ValidateRun(JsonElement run, string agent, string thread, string id)
    {
        if (Required(run, "id") != id || Required(run, "thread_id") != thread || Required(run, "agent_id") != agent)
            throw new JsonException("Kiosapi run identity does not match the requested agent and thread.");
    }

    private static string Segment(string id) => !string.IsNullOrWhiteSpace(id) && id is not ("." or "..") && !id.Contains('/') && !id.Contains('\\')
        && !id.Any(char.IsControl) ? Uri.EscapeDataString(id) : throw new ProviderRequestException("Invalid Kiosapi identifier.");

    private static string Required(JsonElement value, string name) => String(value, name) is { Length: > 0 } text
        ? text : throw new JsonException($"Kiosapi response is missing '{name}'.");

    private static async Task<JsonElement> SendAsync(HttpClient client, string key, HttpMethod method, string path, object? body,
        CancellationToken ct, string? idempotency = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new("Bearer", key);
        if (idempotency is not null) request.Headers.Add("Idempotency-Key", idempotency);
        if (body is not null) request.Content = JsonContent.Create(body, options: Json);
        using var response = await NativeHttp.SendAsync(client, request, ct);
        var result = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        return result.ValueKind == JsonValueKind.Object ? NativeMediaOptions.SafeResult(result, key)
            : throw new JsonException("Kiosapi response must be an object.");
    }
}
