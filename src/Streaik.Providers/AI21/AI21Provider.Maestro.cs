using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.AI21;

internal sealed partial class AI21Provider : IResponsesProvider
{
    private const string Runs = "maestro/runs", RunTool = "ai21_maestro_run";
    private static readonly HashSet<string> MaestroReserved = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "stream", "store", "previous_response_id", "run_id", "status", "tool_choice" };

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await foreach (var part in StreamResponseAsync(request, headers, ct))
        {
            if (part is ResponseCompleted done) return done.Response!;
            if (part is ResponseFailed failed) return failed.Response!;
        }
        throw new JsonException("AI21 Maestro did not finish the run.");
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var body = BuildRun(request);
        var key = ApiKey();
        var auth = Bearer(key);
        using var client = CreateClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        var run = await NativeHttp.PostAsync<Dictionary<string, JsonElement>, JsonElement>(client, Runs, body, auth, headers, Json, timeout.Token);
        var id = String(run, "id");
        if (string.IsNullOrWhiteSpace(id) || id is "." or "..") throw new JsonException("AI21 Maestro did not return a valid run ID.");
        var renderer = new AgentResponses(Maestro, Id, id);
        var callId = id + "_run";
        yield return renderer.Created();
        var arguments = NativeMediaOptions.SafeResult(Element(body), key).GetRawText();
        var index = renderer.NextIndex;
        yield return renderer.StartTool(new() { Id = callId, Name = RunTool, ServerLabel = Id, Arguments = arguments, Status = "in_progress" });
        var polls = 0;
        while (Status(run) is "in_progress" or "queued" or "pending")
        {
            yield return renderer.InProgress(Metadata(run));
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(1), timeout.Token);
                run = await NativeHttp.GetAsync<JsonElement>(client, $"{Runs}/{Uri.EscapeDataString(id)}", auth, timeout.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested)
            { throw new ProviderRequestException("AI21 Maestro did not finish the run in time.", 504); }
            polls++;
        }
        var raw = NativeMediaOptions.SafeResult(run, key);
        var error = Status(run) != "completed";
        var message = ProviderErrorText.Sanitize(String(Property(run, "error"), "message"), [key]) ?? "AI21 Maestro did not complete the run.";
        yield return renderer.EndTool(index, new()
        {
            Id = callId, Name = RunTool, ServerLabel = Id, Arguments = arguments,
            Status = error ? "failed" : "completed", Output = raw, Error = error ? Element(message) : null
        });
        var usageElement = Property(raw, "usage");
        var usage = usageElement.ValueKind == JsonValueKind.Object ? usageElement.Deserialize<ResponseUsage>(ResponseJson.Default) : null;
        if (error)
        {
            yield return renderer.Failed(Metadata(run), message, usage);
            yield break;
        }

        var sources = Property(raw, "data_sources");
        var annotations = new List<object>();
        foreach (var source in Array(Property(sources, "web_search")))
            if (Uri.TryCreate(String(source, "url"), UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http")
                annotations.Add(new { type = "url_citation", url = uri.AbsoluteUri, title = String(source, "title") ?? uri.AbsoluteUri, start_index = 0, end_index = 0 });
        foreach (var source in Array(Property(sources, "file_search")))
            if (String(source, "file_id") is { Length: > 0 } file)
                annotations.Add(new { type = "file_citation", file_id = file, filename = String(source, "file_name") ?? file, index = 0 });
        foreach (var tool in Array(Property(sources, "tool_calls")))
        {
            if (String(tool, "tool_name") is not { Length: > 0 } name) continue;
            foreach (var part in renderer.Tool(new()
            {
                Id = $"{id}_tool_{renderer.NextIndex}", Name = name, ServerLabel = String(tool, "server_label") ?? Id,
                Arguments = RawOr(Property(tool, "parameters"), "{}"), Output = tool.TryGetProperty("response", out var output) ? output : null, Status = "completed"
            })) yield return part;
        }
        var value = Property(raw, "result");
        var answer = value.ValueKind == JsonValueKind.String ? value.GetString() : RawOr(value, "");
        if (!string.IsNullOrEmpty(answer))
            foreach (var part in renderer.Text(answer, annotations.ToArray())) yield return part;
        yield return renderer.Finished(Metadata(run), usage);

        object Metadata(JsonElement result) => new { runId = id, status = Status(result), pollAttempt = polls, raw = NativeMediaOptions.SafeResult(result, key) };
    }

    private static string Status(JsonElement run) => String(run, "status")?.ToLowerInvariant() ?? throw new JsonException("AI21 Maestro run has no status.");
    private static string RawOr(JsonElement value, string fallback) => value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? fallback : value.GetRawText();
    private static JsonElement Element<T>(T value) => JsonSerializer.SerializeToElement(value, Json);

    private static Dictionary<string, JsonElement> BuildRun(ResponseRequest request)
    {
        if (!IsMaestro(request.Model ?? "")) throw new ProviderRequestException("Unknown AI21 Maestro model.", 404);
        if (!string.IsNullOrEmpty(request.PreviousResponseId)) throw new ProviderRequestException("Maestro requires conversation history rather than a previous response ID.");
        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, MaestroReserved);
        if (!options.Keys.Any(key => key.Equals("budget", StringComparison.OrdinalIgnoreCase))
            && request.Reasoning?.Effort is "low" or "medium" or "high")
            NativeMediaOptions.Set(options, "budget", request.Reasoning.Effort);
        var instructions = new List<string>();
        if (options.TryGetValue("system_prompt", out var system) && system.ValueKind != JsonValueKind.Null)
        {
            if (system.ValueKind != JsonValueKind.String) throw new ProviderRequestException("Maestro system_prompt must be a string.");
            instructions.Add(system.GetString()!);
        }
        if (!string.IsNullOrWhiteSpace(request.Instructions)) instructions.Add(request.Instructions);
        var messages = new List<(string Role, string Text)>();
        if (!string.IsNullOrWhiteSpace(request.Input?.Text)) messages.Add(("user", request.Input.Text));
        else foreach (var item in request.Input?.Items ?? [])
        {
            if (item is not ResponseInputMessage message) throw new ProviderRequestException("Maestro accepts conversation messages, not client tool results.", 422);
            var role = message.Role.ToString().ToLowerInvariant();
            var text = message.Content.Text ?? TextContent(JsonSerializer.SerializeToElement(message.Content.Parts, ResponseJson.Default));
            if (string.IsNullOrWhiteSpace(text)) continue;
            if (role is "system" or "developer") instructions.Add(text);
            else messages.Add((role, text));
        }
        if (!messages.Any(message => message.Role == "user")) throw new ProviderRequestException("Maestro requires a user message.");
        NativeMediaOptions.Set(options, "input", messages is [{ Role: "user" } single] ? (object)single.Text
            : messages.Select(message => new { role = message.Role, content = message.Text }).ToArray());
        if (instructions.Count > 0) NativeMediaOptions.Set(options, "system_prompt", string.Join("\n\n", instructions));

        var tools = Array(options.GetValueOrDefault("tools")).ToList();
        foreach (var tool in request.Tools ?? [])
        {
            if (tool.Type is not ("mcp" or "http" or "file_search" or "web_search" or "web_search_preview"))
                throw new ProviderRequestException("Maestro supports provider-executed tools, not client function tools.", 422);
            var fields = JsonSerializer.SerializeToElement(tool, ResponseJson.Default);
            if (tool.Type == "web_search_preview")
            {
                var mapped = fields.EnumerateObject().ToDictionary(field => field.Name, field => field.Value);
                mapped["type"] = Element("web_search");
                fields = Element(mapped);
            }
            tools.Add(fields);
        }
        if (tools.Count > 0) NativeMediaOptions.Set(options, "tools", tools);
        var requirements = Array(options.GetValueOrDefault("requirements")).ToList();
        if (request.Text is { } textSettings)
        {
            var format = Property(Element(textSettings), "format");
            var schema = Property(format, "schema");
            if (String(format, "type") == "json_schema" && schema.ValueKind == JsonValueKind.Object)
                requirements.Add(Element(new { name = String(format, "name") ?? "structured_output",
                    description = $"Return valid JSON matching this schema: {schema.GetRawText()}", is_mandatory = Property(format, "strict").ValueKind != JsonValueKind.False }));
        }
        if (requirements.Count > 0) NativeMediaOptions.Set(options, "requirements", requirements);
        var include = Array(options.GetValueOrDefault("include")).Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString()!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        include.Add("data_sources");
        if (requirements.Count > 0) include.Add("requirements_result");
        NativeMediaOptions.Set(options, "include", include);
        return options;
    }
}
