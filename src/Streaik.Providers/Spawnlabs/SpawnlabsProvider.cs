using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class SpawnlabsRegistration
{
    public static IServiceCollection AddSpawnlabs(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SpawnlabsProvider.Id, "https://spawnapi.spawnlabs.ai/api/v1/");
        return services.AddProvider<SpawnlabsProvider>(SpawnlabsProvider.Id);
    }
}

internal sealed class SpawnlabsProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "spawnlabs";
    internal const string SessionTool = "spawnlabs_session";
    internal const string ReceiptPrefix = "spawnlabs-session-";
    private const string FormPrefix = "spawnlabs-answer-";
    private const string Sessions = "sessions";
    private static readonly string[] Definitions = ["base", "pitch_deck", "presentation", "researcher", "outreach"];
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase) { "model", "stream", "headers", "api_key", "authorization" };
    public bool UsesScopedChatOptions => true;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        if (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id))) yield break;
        foreach (var definition in Definitions)
        {
            ct.ThrowIfCancellationRequested();
            yield return new() { Id = definition, Name = $"Spawnlabs {definition}", OwnedBy = "Spawnlabs", Type = "language", Tags = ["agent"] };
        }
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await foreach (var part in StreamResponseAsync(request, headers, ct))
            switch (part)
            {
                case ResponseCompleted completed: return completed.Response;
                case ResponseIncompleteEvent incomplete: return incomplete.Response;
                case ResponseFailed failed: return failed.Response;
            }
        throw new IOException("Spawnlabs did not produce a terminal result.");
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var model = request.Model;
        if (model is null || !Definitions.Contains(model, StringComparer.Ordinal))
            throw new ProviderRequestException("Select a Spawnlabs agent definition from model discovery.");
        if (request.Tools?.Count > 0) throw new ProviderRequestException("Spawnlabs executes its own agent tools.", 422);
        var input = request.Input?.Items ?? [];
        var messages = input.OfType<ResponseInputMessage>().ToArray();
        if (messages.Where(m => m.Role is ResponseRole.User or ResponseRole.System or ResponseRole.Developer)
            .Any(m => m.Content.Parts?.Any(p => p is not InputTextPart) == true))
            throw new ProviderRequestException("Spawnlabs agent prompts support only text.", 422);

        var options = AgentWireMetadata.ScopedOptions(request, Id, Reserved);
        if (options.Remove("body", out var nativeBody))
        {
            if (nativeBody.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("Spawnlabs body must be an object.");
            foreach (var field in nativeBody.EnumerateObject()) if (!Reserved.Contains(field.Name)) options[field.Name] = field.Value;
        }
        if (options.TryGetValue("definition", out var selected) && (selected.ValueKind != JsonValueKind.String || !selected.ValueEquals(model)))
            throw new ProviderRequestException("Spawnlabs definition conflicts with the selected model.");
        var previous = AgentWireMetadata.Receipt(request, Id, SessionTool, ReceiptPrefix, "session_id");
        var session = TakeString(options, "session_id");
        if (String(previous, "session_id") is { } recorded)
        {
            if (String(previous, "definition") != model || session is not null && session != recorded)
                throw new ProviderRequestException("Spawnlabs session conflicts with the supplied receipt or definition.", 422);
            session = recorded;
        }

        var pollOnly = options.Remove("pollOnly", out var control) ? control.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new ProviderRequestException("Spawnlabs pollOnly must be a boolean.")
        } : false;
        var maxPolls = TakeInt(options, "maxPolls", 300, 1800);
        var delay = TakeInt(options, "pollIntervalMs", 2000, 30000);
        var toolUse = TakeString(options, "tool_use_id");
        var nativeAnswer = options.Remove("answers", out var answers);
        var reply = input.LastOrDefault(item => item is ResponseInputMessage { Role: ResponseRole.User }
            || item is ResponseFunctionCallOutputItem { CallId: { } call } && call.StartsWith(FormPrefix, StringComparison.Ordinal)) as ResponseFunctionCallOutputItem;
        if (nativeAnswer != (toolUse is not null) || nativeAnswer && (answers.ValueKind != JsonValueKind.Object || reply is not null)
            || pollOnly && (nativeAnswer || reply is not null) || session is null && (pollOnly || nativeAnswer || reply is not null))
            throw new ProviderRequestException("Invalid Spawnlabs poll or answer options. Answers require a session and exactly one answer source.");

        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        var token = deadline.Token;
        Action<System.Net.Http.Headers.HttpRequestHeaders> auth = h => h.Add("X-API-Key", key);
        var receipt = new Dictionary<string, JsonElement> { ["definition"] = Value(model) };
        if (session is null)
        {
            options["definition"] = Value(model);
            options["prompt"] = Value(Prompt());
            var system = string.Join("\n\n", new[] { request.Instructions }.Concat(messages.Where(m => m.Role is ResponseRole.System or ResponseRole.Developer)
                .Select(Text)).Where(s => !string.IsNullOrWhiteSpace(s)));
            if (system.Length > 0) options.TryAdd("system_prompt", Value(system));
            var created = await Post(Sessions, options);
            session = Segment(String(created, "session_id"), "session_id from upstream");
            receipt["create"] = Safe(created);
        }
        else
        {
            session = Segment(session, "session_id");
            if (!pollOnly)
            {
                var current = await Poll();
                var state = String(current, "status");
                if (state is not ("completed" or "waiting_for_answer"))
                    throw new ProviderRequestException("Spawnlabs cannot accept a turn in its current state.", 409);
                if (reply is not null || nativeAnswer)
                {
                    var pending = String(Property(current, "waiting_for_answer"), "tool_use_id");
                    if (state != "waiting_for_answer" || string.IsNullOrWhiteSpace(pending)
                        || (reply is not null ? reply.CallId != FormId(session, pending) : toolUse != pending))
                        throw new ProviderRequestException("The answer does not match the pending Spawnlabs question.", 409);
                    receipt["answer"] = Safe(await Post($"{Sessions}/{session}/answer", new { tool_use_id = pending,
                        answers = reply is null ? answers : ReadAnswer(reply) }));
                }
                else receipt["message"] = Safe(await Post($"{Sessions}/{session}/message", new { prompt = Prompt() }));
            }
        }

        receipt["session_id"] = Value(session);
        var wire = new AgentResponses(model, Id);
        var receiptId = ReceiptPrefix + Guid.NewGuid().ToString("N");
        yield return wire.Created();
        var initial = SessionReceipt();
        var added = wire.StartTool(initial);
        yield return added;
        yield return wire.InProgress(Metadata());
        JsonElement snapshot = default;
        for (var poll = 0; poll < maxPolls; poll++)
        {
            snapshot = await Poll();
            if (String(snapshot, "status") != "running" || poll + 1 == maxPolls) break;
            await Task.Delay(delay, token);
        }
        receipt["poll"] = Safe(snapshot);
        yield return wire.EndTool(added.OutputIndex, SessionReceipt());
        if (String(snapshot, "last_assistant_message") is { Length: > 0 } text)
            foreach (var part in wire.Text(AgentWireMetadata.VisibleText(text, key, final: true))) yield return part;

        var status = String(snapshot, "status");
        if (status == "completed") yield return wire.Finished(Metadata());
        else if (status == "error") yield return wire.Failed(Metadata(), "Spawnlabs reported a session failure.");
        else
        {
            if (status == "waiting_for_answer")
            {
                var waiting = Property(snapshot, "waiting_for_answer");
                var pending = String(waiting, "tool_use_id") ?? throw new JsonException("Spawnlabs omitted the question ID.");
                var question = Property(waiting, "question");
                var message = String(question, "question") ?? (question.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
                    ? "Spawnlabs needs your input." : question.ToString());
                var form = new ResponseFunctionCallItem { Id = $"fc_spawnlabs_{Guid.NewGuid():N}", CallId = FormId(session, pending),
                    Name = EchoProvider.InputRequiredTool, Status = "completed", Arguments = Value(new
                    {
                        mode = "form", message = AgentWireMetadata.VisibleText(message, key, final: true),
                        requestedSchema = new { type = "object", properties = new { answers_json = new { type = "string", title = "Answers (JSON)", minLength = 2 } },
                            required = new[] { "answers_json" } }
                    }).GetRawText() };
                foreach (var part in wire.Function(form)) yield return part;
            }
            var result = wire.Result("incomplete", Metadata());
            result.IncompleteDetails = Value(new { reason = status == "waiting_for_answer" ? "input_required" : status });
            yield return wire.Incomplete(result);
        }

        string Prompt() => TakeString(options, "prompt") ?? AgentResponses.LatestText(request)
            ?? throw new ProviderRequestException("Spawnlabs requires a user prompt.");
        Task<JsonElement> Post(string path, object payload) => NativeHttp.PostAsync<object, JsonElement>(client, path, payload, auth, headers, Json, token);
        async Task<JsonElement> Poll()
        {
            var current = await NativeHttp.GetAsync<JsonElement>(client, $"{Sessions}/{session}/poll", auth, token, Json);
            if (String(current, "status") is not ("running" or "completed" or "waiting_for_answer" or "stopped" or "error"))
                throw new JsonException("Spawnlabs returned an invalid session status.");
            return current;
        }
        JsonElement Safe(JsonElement value) => NativeMediaOptions.SafeResult(value, key);
        object Metadata() => new Dictionary<string, JsonElement> { [Id] = Value(receipt) };
        ResponseMcpCallItem SessionReceipt() => AgentWireMetadata.Activity(Id, receiptId, SessionTool, Value(receipt),
            new { session_id = session, definition = model });
    }

    private static JsonElement ReadAnswer(ResponseFunctionCallOutputItem reply)
    {
        try
        {
            var output = JsonSerializer.Deserialize<JsonElement>(reply.Output ?? "null");
            if (Property(output, "structuredContent") is { ValueKind: JsonValueKind.Object } content) output = content;
            if (String(output, "action") == "accept" && String(Property(output, "content"), "answers_json") is { } json
                && JsonSerializer.Deserialize<JsonElement>(json) is { ValueKind: JsonValueKind.Object } answers) return answers;
        }
        catch (JsonException) { }
        throw new ProviderRequestException("Spawnlabs requires an accepted elicitation response with a JSON answers object.");
    }

    private static string Segment(string? value, string field) => value is { Length: > 0 and <= 200 }
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ? value
        : throw new ProviderRequestException($"Invalid Spawnlabs {field}.");
    private static string FormId(string session, string pending) => $"{FormPrefix}{session}~{pending}";
    private static string Text(ResponseInputMessage message) => message.Content.Text ?? string.Join('\n',
        (message.Content.Parts ?? []).OfType<InputTextPart>().Select(p => p.Text));
    private static JsonElement Value<T>(T value) => JsonSerializer.SerializeToElement(value, Json);
    private static string? TakeString(Dictionary<string, JsonElement> values, string name) => !values.Remove(name, out var value) ? null
        : value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString()
        : throw new ProviderRequestException($"Spawnlabs {name} must be a nonempty string.");
    private static int TakeInt(Dictionary<string, JsonElement> values, string name, int fallback, int max) => !values.Remove(name, out var value) ? fallback
        : value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var count) && count >= 1 && count <= max ? count
        : throw new ProviderRequestException($"Spawnlabs {name} must be between 1 and {max}.");
}
