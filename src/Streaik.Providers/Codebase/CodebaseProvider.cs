using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class CodebaseRegistration
{
    public static IServiceCollection AddCodebase(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, CodebaseProvider.Id, "https://codebase.design/api/v1/");
        return services.AddProvider<CodebaseProvider>(CodebaseProvider.Id, "Idempotency-Key");
    }
}

internal sealed partial class CodebaseProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "codebase";
    internal const string ReceiptPrefix = "codebase-build-";
    internal const string ReceiptTool = "codebase_build_executor";
    private const string ReceiptType = "aihappey.codebase.build.v1";
    private const string ModelPrefix = "build/";
    private const string Idempotency = "Idempotency-Key";
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    { "sessionId", "receipt", "type", "provider", "raw", "accepted", "status", "responseHeaders", "operation", "idempotencyKey", "timedOut", "prompt", "stream" };

    private sealed record State(string ProjectId, string SessionId)
    {
        public string Path => "builds/" + Uri.EscapeDataString(SessionId);
    }

    private sealed record Reply(JsonElement Raw, Dictionary<string, string> Headers);
    private sealed record Plan(string Model, string Operation, State? Previous, Dictionary<string, JsonElement> Body,
        string IdempotencyKey, TimeSpan Wait, TimeSpan Poll);

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var reply = await SendAsync(client, key, HttpMethod.Get, "models", ct);
        var models = Property(reply.Raw, "models");
        if (models.ValueKind != JsonValueKind.Array) throw new JsonException("Codebase model catalog is missing its models array.");
        var seen = new HashSet<string>(StringComparer.Ordinal) { "auto" };
        yield return ModelEntry("auto", "Codebase automatic build");
        foreach (var item in Array(models))
        {
            ct.ThrowIfCancellationRequested();
            if (Property(item, "available").ValueKind == JsonValueKind.True && String(item, "id") is { } model
                && ValidModel(model) && seen.Add(model)) yield return ModelEntry(model, "Codebase build: " + (String(item, "name") ?? model));
        }
    }

    private static Model ModelEntry(string id, string name) => new() { Id = ModelPrefix + id, Name = name, Type = "language",
        OwnedBy = "Codebase", Tags = ["agent", "coding"] };

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await foreach (var part in RunAsync(request, headers, false, ct))
        {
            if (part is ResponseCompleted { Response: { } result }) return result;
            if (part is ResponseIncompleteEvent { Response: { } incomplete }) return incomplete;
            if (part is ResponseFailed { Response: { } failed }) return failed;
        }
        throw new IOException("Codebase did not return a terminal result.");
    }

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => RunAsync(request, headers, true, ct);

    private async IAsyncEnumerable<ResponseStreamPart> RunAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, bool stream,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var plan = Prepare(request, headers);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var state = plan.Previous;
        Reply? accepted = null;
        if (plan.Operation == "retry")
        {
            var before = await StatusAsync(client, key, state!, ct);
            ValidateState(state!, before.Raw);
            accepted = await SendAsync(client, key, HttpMethod.Post, state!.Path + "/retry", ct, plan.Body, plan.IdempotencyKey, allowEmpty: true);
            if (String(accepted.Raw, "sessionId") is { } replacement)
            {
                if (!ValidId(replacement)) throw new JsonException("Codebase returned an invalid retry session ID.");
                state = state with { SessionId = replacement };
            }
        }
        else if (plan.Operation == "build")
        {
            accepted = await SendAsync(client, key, HttpMethod.Post, "builds", ct, plan.Body, plan.IdempotencyKey);
            state = ReadState(accepted.Raw) ?? throw new JsonException("Codebase build acceptance is missing a valid project or session ID.");
            var expected = plan.Previous?.ProjectId ?? ScalarString(plan.Body.GetValueOrDefault("projectId"));
            if (expected is not null && state.ProjectId != expected)
                throw new JsonException("Codebase did not continue the requested project.");
        }
        var current = state!;
        var writer = new AgentResponses(ModelPrefix + plan.Model, Id);
        var toolId = ReceiptPrefix + Guid.NewGuid().ToString("N");
        var arguments = Safe(ToElement(new { operation = plan.Operation, prompt = ScalarString(plan.Body.GetValueOrDefault("prompt")),
            projectId = current.ProjectId, sessionId = current.SessionId, model = plan.Model }), key).GetRawText();
        var index = writer.NextIndex;
        if (stream)
        {
            yield return writer.Created();
            yield return writer.StartTool(new() { Id = toolId, Name = ReceiptTool, ServerLabel = Id, Status = "in_progress", Arguments = arguments });
        }

        var (last, timedOut) = await FollowAsync(client, key, current, plan, ct);
        var status = last is null ? default : Safe(last.Raw, key);
        var acceptance = accepted is null ? default : Safe(accepted.Raw, key);
        var receipt = Safe(ToElement(new { type = ReceiptType, provider = Id, projectId = current.ProjectId, sessionId = current.SessionId,
            model = Id + "/" + ModelPrefix + plan.Model, operation = plan.Operation, idempotencyKey = plan.IdempotencyKey,
            accepted = Nullable(acceptance), status = Nullable(status), responseHeaders = accepted?.Headers, timedOut }), key);
        // A terminal executor receipt is usable even if the upstream build failed or outlived the request deadline.
        var tool = new ResponseMcpCallItem { Id = toolId, Name = ReceiptTool, ServerLabel = Id, Status = "completed", Arguments = arguments,
            Output = ToElement(new { content = System.Array.Empty<object>(), structuredContent = receipt }) };
        var answer = Answer(status, acceptance, timedOut);
        if (stream)
        {
            yield return writer.EndTool(index, tool);
            foreach (var part in writer.Text(answer)) yield return part;
        }
        else
        {
            writer.Add(tool);
            writer.Add(writer.Message(answer));
        }

        var nativeStatus = String(status, "status");
        if (!timedOut && nativeStatus == "completed") yield return writer.Finished(receipt);
        else if (!timedOut && nativeStatus is "failed" or "rejected" or "cancelled")
        {
            var result = writer.Result(nativeStatus == "cancelled" ? "cancelled" : "failed", receipt);
            result.Error = new() { Code = "codebase_build_" + nativeStatus, Message = FailureText(status) ?? "Codebase build " + nativeStatus + "." };
            yield return writer.Failed(result);
        }
        else yield return writer.Incomplete(writer.Result("incomplete", receipt));
    }

    private static async Task<(Reply? Last, bool TimedOut)> FollowAsync(HttpClient client, string key, State state, Plan plan, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(plan.Wait);
        Reply? last = null;
        try
        {
            while (true)
            {
                var poll = await StatusAsync(client, key, state, deadline.Token);
                ValidateState(state, poll.Raw);
                last = poll;
                var status = String(last.Raw, "status");
                if (status is "completed" or "failed" or "cancelled" or "rejected" or "idle") return (last, false);
                if (status != "building") throw new JsonException("Codebase returned an unknown build status.");
                await Task.Delay(plan.Poll, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested) { return (last, true); }
    }

    private static async Task<Reply> StatusAsync(HttpClient client, string key, State state, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
            try { return await SendAsync(client, key, HttpMethod.Get, state.Path + "/status", ct); }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.ServiceUnavailable && attempt < 2)
            { await Task.Delay(TimeSpan.FromSeconds(attempt + 1), ct); }
    }

    private static async Task<Reply> SendAsync(HttpClient client, string key, HttpMethod method, string path, CancellationToken ct,
        Dictionary<string, JsonElement>? body = null, string? idempotency = null, bool allowEmpty = false)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-API-Key", key);
        request.Headers.Accept.ParseAdd("application/json");
        if (idempotency is not null) request.Headers.Add(Idempotency, idempotency);
        if (body is not null) request.Content = JsonContent.Create(body, options: Json);
        using var response = await NativeHttp.SendAsync(client, request, ct);
        var raw = allowEmpty ? ParseOptional(await response.Content.ReadAsStringAsync(ct))
            : await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        if (raw.ValueKind != JsonValueKind.Object) throw new JsonException("Expected a Codebase JSON response object.");
        return new(raw, NativeHttp.SafeResponseMetadataHeaders(response));
    }

    private static JsonElement ParseOptional(string body) => string.IsNullOrWhiteSpace(body) ? ToElement(new { })
        : JsonSerializer.Deserialize<JsonElement>(body, Json);

    private static void ValidateState(State state, JsonElement raw)
    {
        if (ReadState(raw) != state) throw new JsonException("Codebase status does not match the receipt's project and session.");
    }

    private static string Answer(JsonElement raw, JsonElement accepted, bool timedOut)
    {
        var status = String(raw, "status");
        var lines = new List<string> { timedOut ? "Codebase build is still running or its final state could not be read. Preserve the executor receipt to check its status."
            : status == "completed" ? String(raw, "summary") ?? "Codebase build completed." : "Codebase build status: " + (status ?? "unknown") + "." };
        if (status != "completed" && FailureText(raw) is { } failure) lines.Add(failure);
        if (Property(raw, "interrupted").ValueKind == JsonValueKind.True) lines.Add("The build was interrupted by a provider server restart.");
        foreach (var (field, title) in new[] { ("previewUrl", "Preview"), ("workspaceUrl", "Workspace"), ("sourceUrl", "Source ZIP (API key required)") })
            if (Uri.TryCreate(String(raw, field) ?? String(accepted, field), UriKind.Absolute, out var uri)
                && uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0)
                lines.Add($"[{title}](<{uri.AbsoluteUri}>)");
        return string.Join('\n', lines);
    }

    private static string? FailureText(JsonElement raw) => String(Property(raw, "failure"), "message") ?? String(raw, "error");
    private static State? ReadState(JsonElement raw) => String(raw, "projectId") is { } project && ValidId(project)
        && String(raw, "sessionId") is { } session && ValidId(session) ? new(project, session) : null;
    private static bool ValidId(string id) => id is { Length: > 0 and <= 256 } && id is not ("." or "..")
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
    private static bool ValidModel(string model) => model is { Length: > 0 and <= 256 } && !string.IsNullOrWhiteSpace(model) && !model.Any(char.IsControl);
    private static JsonElement Safe(JsonElement value, string key) => NativeMediaOptions.SafeResult(value, key);
    private static JsonElement ToElement<T>(T value) => JsonSerializer.SerializeToElement(value, Json);
    private static JsonElement? Nullable(JsonElement value) => value.ValueKind == JsonValueKind.Undefined ? null : value;
}
