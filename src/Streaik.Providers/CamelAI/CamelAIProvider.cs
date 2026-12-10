using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.CamelAI;

public static class CamelAIRegistration
{
    public static IServiceCollection AddCamelAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, CamelAIProvider.Id, (_, client) =>
        {
            client.BaseAddress = new Uri("https://run.camelai.com/");
            client.Timeout = Timeout.InfiniteTimeSpan;
        });
        return services.AddProvider<CamelAIProvider>(CamelAIProvider.Id, "traceparent");
    }
}

internal sealed partial class CamelAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "camelai";
    private const int AttachmentLimit = 30 * 1024 * 1024;
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase) { "model", "stream", "agentId" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        using var client = clients.CreateClient(Id);
        var raw = await SendAsync(client, RequiredKey(credentials, Id), HttpMethod.Get, "v1/agents", null, deadline.Token);
        if (raw.ValueKind != JsonValueKind.Array) throw new JsonException("Expected a CamelRun agent list.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var agent in Array(raw))
            if (String(agent, "id") is { } id && ValidSegment(id) && seen.Add(id))
                yield return new() { Id = $"agents/{id}", Name = String(agent, "name") ?? id, Type = "language", OwnedBy = "CamelAI", Tags = ["agent"],
                    Description = $"CamelRun agent using {String(agent, "model")}. History and workspace belong to this agent." };
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var plan = Plan(request);
        using var deadline = Deadline(plan, ct);
        using var client = clients.CreateClient(Id);
        var key = RequiredKey(credentials, Id);
        var record = await BeginAsync(client, key, plan, headers, deadline.Token);
        record = await SettleAsync(client, key, plan, record, deadline.Token);
        var outcome = await OutcomeAsync(client, key, plan, record, deadline.Token);
        var writer = new AgentResponses(request.Model!, Id);
        if (outcome.Text is { Length: > 0 } text) writer.Add(writer.Message(text));
        foreach (var file in outcome.Files) writer.Add(FileItem(file, key));
        return Result(writer, outcome, []);
    }

    private sealed record TurnPlan(string Agent, string Operation, int Timeout, bool Subagents, Dictionary<string, JsonElement> Options,
        Dictionary<string, JsonElement>? Prompt, InputFilePart[] Files)
    {
        internal string Path => $"v1/agents/{Uri.EscapeDataString(Agent)}";
    }

    private static TurnPlan Plan(ResponseRequest request)
    {
        if (request.Model?.Split('/') is not ["agents", var agent] || !ValidSegment(agent))
            throw new ProviderRequestException("Select camelai/agents/{agentId}.");
        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, Reserved);
        var operation = Option(options, "operation") ?? "prompt";
        if (operation is not ("prompt" or "request" or "inputs" or "answer")) throw new ProviderRequestException("Unknown CamelRun operation.");
        var timeout = options.TryGetValue("timeoutSeconds", out var time)
            ? time.ValueKind == JsonValueKind.Number && time.TryGetInt32(out var seconds) && seconds is >= 1 and <= 86400 ? seconds
                : throw new ProviderRequestException("CamelRun timeoutSeconds must be 1–86400.") : 7200;
        var subagents = options.GetValueOrDefault("subagents").ValueKind == JsonValueKind.True;
        if (operation != "prompt") return new(agent, operation, timeout, subagents, options, null, []);

        var choice = request.ToolChoice is JsonElement { ValueKind: JsonValueKind.String } element ? element.GetString() : request.ToolChoice as string;
        if (request.Tools?.Any() == true || request.ToolChoice is not null && choice is not ("auto" or "none")
            || !string.IsNullOrWhiteSpace(request.Instructions) || request.Temperature is not null || request.TopP is not null
            || request.MaxToolCalls is not null || request.ParallelToolCalls == true)
            throw new ProviderRequestException("CamelRun uses its configured instructions and tools; it does not support gateway sampling settings.", 422);
        var messages = (request.Input?.Items ?? []).OfType<ResponseInputMessage>().ToArray();
        if (messages.Any(m => m.Role is ResponseRole.System or ResponseRole.Developer))
            throw new ProviderRequestException("CamelRun uses its configured instructions.", 422);
        var user = messages.LastOrDefault(m => m.Role == ResponseRole.User);
        var parts = user?.Content.Parts ?? [];
        if (parts.Any(part => part is not (InputTextPart or InputFilePart)))
            throw new ProviderRequestException("CamelRun accepts text and file attachments only.", 422);
        var prompt = Object(options, "prompt", optional: true);
        if (!prompt.ContainsKey("text"))
            NativeMediaOptions.Set(prompt, "text", user?.Content.Text ?? (user is null ? request.Input?.Text ?? "" : string.Join('\n', parts.OfType<InputTextPart>().Select(p => p.Text))));
        if (prompt["text"].ValueKind != JsonValueKind.String) throw new ProviderRequestException("CamelRun prompt.text must be a string.");
        if (!prompt.ContainsKey("requestId")) NativeMediaOptions.Set(prompt, "requestId", Guid.NewGuid().ToString("N"));
        _ = Segment(prompt, "requestId");
        if (!prompt.ContainsKey("output") && request.Text is { } text && Property(Element(text), "format") is { ValueKind: JsonValueKind.Object } format
            && String(format, "type") != "text")
        {
            var schema = Property(format, "schema");
            if (schema.ValueKind == JsonValueKind.Undefined) schema = Property(Property(format, "json_schema"), "schema");
            if (String(schema, "type") != "object") throw new ProviderRequestException("CamelRun structured output requires an object JSON Schema.", 422);
            NativeMediaOptions.Set(prompt, "output", new { schema });
        }
        if (prompt.GetValueOrDefault("output").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) && Option(prompt, "whileRunning") == "steer")
            throw new ProviderRequestException("CamelRun structured output cannot be combined with whileRunning: steer.");
        if (prompt.TryGetValue("files", out var files) && files.ValueKind is not (JsonValueKind.Array or JsonValueKind.Null))
            throw new ProviderRequestException("CamelRun prompt.files must be an array.");
        return new(agent, operation, timeout, subagents, options, prompt, [.. parts.OfType<InputFilePart>()]);
    }

    private static async Task<JsonElement> BeginAsync(HttpClient client, string key, TurnPlan plan, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        switch (plan.Operation)
        {
            case "request": return await SendAsync(client, key, HttpMethod.Get, $"{plan.Path}/requests/{Segment(plan.Options, "requestId")}", null, ct);
            case "inputs": return InputRequired("inputs", new { inputs = await PendingAsync(client, key, plan, ct) });
            case "answer":
                var accepted = await SendAsync(client, key, HttpMethod.Post, $"{plan.Path}/inputs/{Segment(plan.Options, "inputId")}",
                    Object(plan.Options, "answer"), ct, idempotency: Option(plan.Options, "idempotencyKey"));
                return Property(accepted, "request") is { ValueKind: JsonValueKind.Object } next ? next : InputRequired("answer", accepted);
        }

        var prompt = plan.Prompt!;
        var files = Array(prompt.GetValueOrDefault("files")).ToList();
        if (plan.Files.Length > 16) throw new ProviderRequestException("CamelRun accepts at most sixteen inline attachments.", 413);
        foreach (var file in plan.Files) files.Add(await UploadAsync(client, key, plan, prompt, file, ct));
        if (plan.Files.Length > 0) NativeMediaOptions.Set(prompt, "files", files);
        return await SendAsync(client, key, HttpMethod.Post, $"{plan.Path}/prompt", prompt, ct,
            traceparent: headers.GetValueOrDefault("traceparent"), stable: true);
    }

    private static async Task<JsonElement> UploadAsync(HttpClient client, string key, TurnPlan plan, Dictionary<string, JsonElement> prompt, InputFilePart file, CancellationToken ct)
    {
        if (file.FileData is null && file.FileUrl is null && file.FileId is { Length: > 0 } path) return Element(new { path });
        var data = file.FileData ?? (file.FileUrl?.StartsWith("data:", StringComparison.OrdinalIgnoreCase) == true ? file.FileUrl : null)
            ?? throw new ProviderRequestException("CamelRun files require inline content or an existing workspace path; remote URLs are not downloaded.", 422);
        if (data.Length > AttachmentLimit * 4 / 3 + 1024) throw new ProviderRequestException("CamelRun attachment exceeds the inline size limit.", 413);
        var name = file.Filename ?? $"attachment-{Guid.NewGuid():N}";
        if (!ValidSegment(name)) throw new ProviderRequestException("Invalid CamelRun attachment filename.");
        var attachment = data.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            ? EmbeddedAttachment.FromDataUrl(data, name) : EmbeddedAttachment.FromBase64(data, null, name);
        using var upload = new HttpRequestMessage(HttpMethod.Put, $"{plan.Path}/uploads/{Segment(prompt, "requestId")}/{Uri.EscapeDataString(name)}")
        { Content = new ByteArrayContent(attachment.Bytes) };
        upload.Content.Headers.ContentType = new(attachment.MediaType);
        upload.Headers.Authorization = new("Bearer", key);
        using var response = await NativeHttp.SendAsync(client, upload, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        return Element(new { path = String(raw, "path") ?? throw new JsonException("CamelRun upload returned no path.") });
    }

    private static async Task<JsonElement> SettleAsync(HttpClient client, string key, TurnPlan plan, JsonElement record, CancellationToken ct)
    {
        while (String(record, "state") == "running")
        {
            var id = String(record, "id");
            if (id is null || !ValidSegment(id)) throw new JsonException("CamelRun returned an invalid request ID.");
            record = await SendAsync(client, key, HttpMethod.Get, $"{plan.Path}/requests/{Uri.EscapeDataString(id)}?wait=25", null, ct);
            if (String(record, "state") == "running") await Task.Delay(100, ct);
        }
        if (String(record, "state") != "completed") throw new JsonException("CamelRun returned an unknown request state.");
        return record;
    }

    private sealed record Outcome(string Status, string? Text, string? Error, string? Code, string? Stopped,
        JsonElement Raw, JsonElement Inputs, JsonElement[] Files, ResponseUsage? Usage);

    private static async Task<Outcome> OutcomeAsync(HttpClient client, string key, TurnPlan plan, JsonElement record, CancellationToken ct)
    {
        var raw = NativeMediaOptions.SafeResult(AgentWireMetadata.Safe(record), key);
        var outcome = Property(raw, "outcome");
        var result = Property(outcome, "result");
        var stopped = String(raw, "stopped") ?? String(result, "stopped");
        var error = String(raw, "error") ?? String(outcome, "error") ?? String(result, "error");
        var status = error is not null || stopped is "spend_limit" or "turn_limit" || String(raw, "status") == "failed" ? "failed"
            : stopped == "input_required" || String(raw, "status") == "input_required" ? "incomplete" : "completed";
        var inputs = Property(result, "inputs");
        if (status == "incomplete" && inputs.ValueKind == JsonValueKind.Undefined)
            inputs = NativeMediaOptions.SafeResult(AgentWireMetadata.Safe(await PendingAsync(client, key, plan, ct)), key);
        var final = Property(result, "output");
        return new(status, final.ValueKind == JsonValueKind.Object ? final.GetRawText() : String(result, "reply"), error,
            String(result, "code"), stopped, raw, inputs, [.. Array(Property(result, "presented"))], Usage(Property(result, "usage")));
    }

    private static ResponseResult Result(AgentResponses writer, Outcome outcome, IReadOnlyList<JsonElement> events)
    {
        var response = writer.Result(outcome.Status, Metadata(outcome, events), outcome.Usage);
        if (outcome.Status == "failed") response.Error = new() { Code = outcome.Code ?? "camelai_error", Message = outcome.Error ?? "CamelRun stopped before completing the turn." };
        return response;
    }

    private static object Metadata(Outcome outcome, IReadOnlyList<JsonElement> events) => new
    { raw = outcome.Raw, requestId = String(outcome.Raw, "id"), status = outcome.Status == "incomplete" ? "input_required" : outcome.Status,
        stopped = outcome.Stopped, inputs = outcome.Inputs.ValueKind == JsonValueKind.Undefined ? (JsonElement?)null : outcome.Inputs, events };

    private static ResponseUsage? Usage(JsonElement raw)
    {
        if (raw.ValueKind != JsonValueKind.Object) return null;
        int? Count(string name) => Property(raw, name) is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out var count) && count >= 0 ? count : null;
        var input = Count("input"); var output = Count("output");
        return new() { InputTokens = input, OutputTokens = output, TotalTokens = input is int i && output is int o && i <= int.MaxValue - o ? i + o : null,
            InputTokensDetails = new() { CachedTokens = Count("cacheRead"), CacheWriteTokens = Count("cacheWrite") },
            OutputTokensDetails = new() { ReasoningTokens = Count("reasoning") }, Raw = raw };
    }

    private static ResponseMcpCallItem FileItem(JsonElement file, string key) => AgentWireMetadata.Activity(Id, $"camel_file_{Guid.NewGuid():N}",
        "camelai_presented_file", NativeMediaOptions.SafeResult(file, key));

    private static Task<JsonElement> PendingAsync(HttpClient client, string key, TurnPlan plan, CancellationToken ct)
        => SendAsync(client, key, HttpMethod.Get, $"{plan.Path}/inputs?state=pending", null, ct);

    private static JsonElement InputRequired(string id, object result) => Element(new { id, state = "completed", status = "input_required", outcome = new { result } });
    private static JsonElement Element<T>(T value) => JsonSerializer.SerializeToElement(value, Json);

    private static async Task<JsonElement> SendAsync(HttpClient client, string key, HttpMethod method, string path,
        Dictionary<string, JsonElement>? body, CancellationToken ct, string? idempotency = null, string? traceparent = null, bool stable = false)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var message = new HttpRequestMessage(method, path);
            message.Headers.Authorization = new("Bearer", key);
            if (body is not null) message.Content = JsonContent.Create(body, options: Json);
            if (idempotency is not null)
            {
                if (idempotency.Length is 0 or > 512 || idempotency.Any(char.IsControl)) throw new ProviderRequestException("Invalid CamelRun idempotency key.");
                message.Headers.Add("Idempotency-Key", idempotency);
            }
            if (traceparent is not null) NativeHttp.ApplyHeaders(message, new Dictionary<string, string> { ["traceparent"] = traceparent });
            using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
            if (attempt < 2 && (method == HttpMethod.Get || stable || idempotency is not null)
                && response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
            {
                var delay = response.Headers.RetryAfter?.Delta ?? (response.Headers.RetryAfter?.Date - DateTimeOffset.UtcNow) ?? TimeSpan.FromSeconds(attempt + 1);
                await Task.Delay(delay > TimeSpan.Zero ? delay : TimeSpan.Zero, ct);
                continue;
            }
            await NativeHttp.EnsureSuccessAsync(response, message, message.Headers, ct);
            return await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        }
    }

    private static CancellationTokenSource Deadline(TurnPlan plan, CancellationToken ct)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(plan.Timeout));
        return deadline;
    }

    private static Dictionary<string, JsonElement> Object(Dictionary<string, JsonElement> options, string name, bool optional = false)
        => options.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.Object
            ? NativeMediaOptions.Read(Id, value.EnumerateObject().ToDictionary(p => p.Name, p => p.Value), Reserved)
            : optional && value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? []
            : throw new ProviderRequestException($"CamelRun {name} must be an object.");

    private static string? Option(Dictionary<string, JsonElement> options, string name) => options.TryGetValue(name, out var value)
        ? value.ValueKind == JsonValueKind.String ? value.GetString() : throw new ProviderRequestException($"CamelRun {name} must be a string.") : null;
    private static bool ValidSegment(string value) => value.Length is > 0 and <= 512 && value is not ("." or "..") && !value.Any(c => char.IsControl(c) || c is '/' or '\\' or '%');
    private static string Segment(Dictionary<string, JsonElement> options, string name) => Option(options, name) is { } value && ValidSegment(value)
        ? Uri.EscapeDataString(value) : throw new ProviderRequestException($"Invalid CamelRun {name}.");
}
