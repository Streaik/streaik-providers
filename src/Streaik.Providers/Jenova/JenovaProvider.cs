using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Jenova;

public static class JenovaRegistration
{
    public static IServiceCollection AddJenova(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, JenovaProvider.Id, (_, client) =>
        {
            client.BaseAddress = new Uri("https://api.jenova.ai/v1/");
            client.Timeout = Timeout.InfiniteTimeSpan;
        });
        PublicMediaDelivery.AddClient(services, JenovaProvider.Assets);
        return services.AddProvider<JenovaProvider>(JenovaProvider.Id, "Idempotency-Key");
    }
}

internal sealed class JenovaProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "jenova";
    internal const string Assets = "jenova-assets";
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase)
    { "stream", "session_id", "run_id", "idempotency_key", "idempotency-key", "raw", "messages", "input", "providerMetadata" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { Length: > 0 } key) yield break;
        using var timeout = Deadline(ct, TimeSpan.FromSeconds(30));
        using var api = clients.CreateClient(Id);
        var agents = await NativeHttp.GetAsync<JsonElement>(api, "agents", NativeHttp.Bearer(key), timeout.Token);
        var models = await NativeHttp.GetAsync<JsonElement>(api, "models", NativeHttp.Bearer(key), timeout.Token);
        if (Property(agents, "agents") is not { ValueKind: JsonValueKind.Array } agentList
            || Property(models, "models") is not { ValueKind: JsonValueKind.Array } modelList)
            throw new JsonException("Jenova did not return valid agent and model catalogs.");
        foreach (var row in agentList.EnumerateArray())
            if (String(row, "agent") is { } agent && NativeVideoMedia.ValidId(agent))
                yield return new() { Id = "agent/" + agent, Name = String(row, "display_name") ?? agent,
                    Description = String(row, "description"), OwnedBy = "Jenova", Type = "language", Tags = ["agent"] };
        foreach (var row in modelList.EnumerateArray())
            if (String(row, "id") is { } model && NativeVideoMedia.ValidId(model))
            {
                var reasoning = String(row, "thinking_variant");
                yield return new() { Id = "model/" + model, Name = String(row, "name") ?? model, OwnedBy = "Jenova", Type = "language",
                    Description = reasoning is null ? String(row, "description") : $"Reasoning variant: {reasoning}", Tags = reasoning is null ? ["model"] : ["model", "reasoning"] };
            }
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var call = Prepare(request, headers, stream: false);
        using var deadline = Deadline(ct, TimeSpan.FromMinutes(10));
        using var api = clients.CreateClient(Id);
        using var response = await PostAsync(api, call, false, deadline.Token);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, deadline.Token);
        var writer = new AgentResponses(request.Model!, Id);
        var run = new Run(call.Session, HeaderRun(response));
        run.Update(raw);
        var state = String(raw, "status");
        var pending = response.StatusCode == HttpStatusCode.Accepted || state is "processing" or "queued" or "cancelled";
        if (!pending && String(raw, "content") is { Length: > 0 } text) writer.Add(writer.Message(text));
        var files = pending ? [] : await FilesAsync(raw, call.Key, deadline.Token);
        return writer.Result(pending ? Status(state) : "completed", Metadata(raw, call.Key, run, files: files), Usage(raw));
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var call = Prepare(request, headers, stream: true);
        using var deadline = Deadline(ct, TimeSpan.FromMinutes(10));
        using var api = clients.CreateClient(Id);
        using var response = await PostAsync(api, call, true, deadline.Token);
        var run = new Run(call.Session, HeaderRun(response));
        try
        {
            await foreach (var part in StreamTurnAsync(request.Model!, call, api, response, run, deadline.Token)) yield return part;
        }
        finally
        {
            if (!run.Ended && deadline.IsCancellationRequested && NativeVideoMedia.ValidId(run.Session) && NativeVideoMedia.ValidId(run.Id))
                await CancelAsync(api, call.Key, run);
        }
    }

    private async IAsyncEnumerable<ResponseStreamPart> StreamTurnAsync(string model, Turn call, HttpClient api, HttpResponseMessage response,
        Run run, [EnumeratorCancellation] CancellationToken ct)
    {
        var writer = new AgentResponses(model, Id);
        yield return writer.Created();
        if (response.StatusCode == HttpStatusCode.Accepted)
        {
            var accepted = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
            run.Update(accepted);
            run.Ended = true;
            var metadata = Metadata(accepted, call.Key, run, "accepted");
            yield return writer.InProgress(metadata);
            var terminal = writer.Finished(metadata, Usage(accepted));
            terminal.Response!.Status = Status(String(accepted, "status"));
            yield return terminal;
            yield break;
        }

        var text = new StringBuilder();
        var reasoning = new StringBuilder();
        var files = new List<OutputFile>();
        var fetched = new HashSet<string>(StringComparer.Ordinal);
        var index = -1;
        var thoughtIndex = -1;
        var item = 0;
        string? textId = null, thoughtId = null;
        await foreach (var (eventName, data) in NativeHttp.ReadNamedSseAsync(response, ct))
        {
            var raw = eventName == "ping" ? JsonSerializer.SerializeToElement(data, Json) : JsonSerializer.Deserialize<JsonElement>(data, Json);
            run.Update(raw);
            var kind = eventName ?? String(raw, "event") ?? "event";
            if (kind != "stream_ended") yield return writer.InProgress(Metadata(raw, call.Key, run, kind));
            switch (kind)
            {
                case "stream_thinking":
                    if (index >= 0)
                    {
                        foreach (var part in writer.EndText(index, text.ToString(), itemId: textId)) yield return part;
                        text.Clear(); index = -1;
                    }
                    if (thoughtIndex < 0)
                    {
                        thoughtIndex = writer.NextIndex; thoughtId = $"jenova_reasoning_{item++}";
                        yield return writer.StartReasoning(thoughtId);
                    }
                    if (String(raw, "content") is { Length: > 0 } thought)
                    {
                        reasoning.Append(thought);
                        yield return writer.ReasoningDelta(thoughtIndex, thought, thoughtId);
                    }
                    break;
                case "stream_delta":
                    if (thoughtIndex >= 0)
                    {
                        foreach (var part in writer.EndReasoning(thoughtIndex, reasoning.ToString(), thoughtId)) yield return part;
                        reasoning.Clear(); thoughtIndex = -1;
                    }
                    if (index < 0)
                    {
                        index = writer.NextIndex; textId = $"jenova_text_{item++}";
                        foreach (var part in writer.StartText(textId)) yield return part;
                    }
                    if (String(raw, "chunk_content") is { Length: > 0 } delta)
                    {
                        text.Append(delta);
                        yield return writer.TextDelta(index, delta, textId);
                    }
                    break;
                case "message_completed" when String(raw, "type") == "external" && String(Property(raw, "from"), "type") == "agent":
                    if (run.Session is { } session && NativeVideoMedia.ValidId(session) && String(raw, "message_id") is { } message
                        && NativeVideoMedia.ValidId(message) && fetched.Add(message))
                    {
                        var info = await NativeHttp.GetAsync<JsonElement>(api, $"sessions/{Uri.EscapeDataString(session)}/messages/{Uri.EscapeDataString(message)}",
                            NativeHttp.Bearer(call.Key), ct);
                        if (files.Count >= 16) throw new ProviderRequestException("Jenova returned too many files.", 413);
                        files.AddRange(await FilesAsync(info, call.Key, ct, files.Sum(file => file.Url.Length), 16 - files.Count));
                        yield return writer.InProgress(Metadata(info, call.Key, run, "message", files: null));
                    }
                    break;
                case "stream_error":
                    run.Error = true;
                    break;
                case "stream_ended":
                    run.Ended = true;
                    if (thoughtIndex >= 0)
                        foreach (var part in writer.EndReasoning(thoughtIndex, reasoning.ToString(), thoughtId)) yield return part;
                    if (index >= 0)
                        foreach (var part in writer.EndText(index, text.ToString(), itemId: textId)) yield return part;
                    var metadata = Metadata(raw, call.Key, run, kind, files);
                    yield return Property(raw, "success").ValueKind == JsonValueKind.True && !run.Error
                        ? writer.Finished(metadata, Usage(raw)) : writer.Failed(metadata, "Jenova agent run failed.", Usage(raw));
                    yield break;
            }
        }
        throw new IOException("Jenova SSE ended before stream_ended.");
    }

    private Turn Prepare(ResponseRequest request, IReadOnlyDictionary<string, string> headers, bool stream)
    {
        if (!string.IsNullOrWhiteSpace(request.Instructions) || request.Tools?.Any() == true || request.ToolChoice is not null
            || request.Temperature.HasValue || request.TopP.HasValue || request.MaxOutputTokens.HasValue || request.MaxToolCalls.HasValue
            || request.ParallelToolCalls.HasValue || request.Text is not null || request.PreviousResponseId is not null)
            throw new ProviderRequestException("Jenova uses agent-configured instructions, tools and generation settings. Continue with jenova.session_id.", 422);

        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        var body = NativeMediaOptions.Read(Id, request.AdditionalProperties, Controls);
        var session = Option(options, "session_id") ?? String(Property(request.AdditionalProperties?.GetValueOrDefault("providerMetadata") ?? default, Id), "session_id");
        if (session is not null && !NativeVideoMedia.ValidId(session)) throw new ProviderRequestException("Invalid Jenova session ID.");
        var selected = request.Model?.Split('/', 2);
        var agent = selected is ["agent", var slug] ? slug : Option(options, "agent");
        var model = Option(options, "model") ?? (selected is ["model", var overrideModel] ? overrideModel : null);
        if (!NativeVideoMedia.ValidId(agent) || model is not null && !NativeVideoMedia.ValidId(model))
            throw new ProviderRequestException("Select jenova/agent/{agent} or jenova/model/{model} with a Jenova agent option.");
        if (options.GetValueOrDefault("ephemeral") is { ValueKind: JsonValueKind.True } && (session is not null || !stream))
            throw new ProviderRequestException("Jenova ephemeral turns must stream and cannot continue a session.");

        var items = request.Input?.Items ?? [];
        var messages = items.OfType<ResponseInputMessage>().ToArray();
        if (messages.Any(message => message.Role is ResponseRole.System or ResponseRole.Developer))
            throw new ProviderRequestException("Jenova instructions are configured on the agent.", 422);
        if (session is null && (messages.Count(message => message.Role == ResponseRole.User) > 1 || messages.Any(message => message.Role == ResponseRole.Assistant)))
            throw new ProviderRequestException("Jenova chat history requires an explicit session_id.");
        var latest = messages.LastOrDefault(message => message.Role == ResponseRole.User);
        var text = new List<string>();
        var files = new List<string>();
        if ((latest?.Content.Text ?? request.Input?.Text) is { } content) text.Add(content);
        foreach (var part in latest?.Content.Parts ?? [])
        {
            if (part is InputTextPart t) text.Add(t.Text);
            else if (part is InputFilePart file) files.Add(RequireHttps(file.FileUrl ?? file.FileData));
            else if (part is InputImagePart image) files.Add(RequireHttps(image.ImageUrl));
            else throw new ProviderRequestException("Jenova accepts text and HTTPS file URLs.", 422);
        }
        var prompt = string.Join('\n', text.Where(value => !string.IsNullOrWhiteSpace(value)));
        if (prompt.Length > 0) NativeMediaOptions.Set(body, "content", prompt);
        if (files.Count > 0) NativeMediaOptions.Set(body, "file_urls", files.Distinct(StringComparer.Ordinal).ToArray());
        if (body.TryGetValue("file_urls", out var fileUrls))
        {
            if (fileUrls.ValueKind != JsonValueKind.Array) throw new ProviderRequestException("Jenova file_urls must be an array.");
            foreach (var file in fileUrls.EnumerateArray()) _ = RequireHttps(file.ValueKind == JsonValueKind.String ? file.GetString() : null);
        }
        if (string.IsNullOrWhiteSpace(Option(body, "content")) && (fileUrls.ValueKind != JsonValueKind.Array || fileUrls.GetArrayLength() == 0))
            throw new ProviderRequestException("Jenova requires user text or HTTPS file URLs.");
        if (session is null) NativeMediaOptions.Set(body, "agent", agent);
        else { body.Remove("agent"); body.Remove("ephemeral"); body.Remove("session_name"); }
        NativeMediaOptions.Set(body, "stream", stream);
        if (model is not null) NativeMediaOptions.Set(body, "model", model);
        var idempotency = headers.FirstOrDefault(entry => entry.Key.Equals("Idempotency-Key", StringComparison.OrdinalIgnoreCase)).Value
            ?? Option(options, "idempotency_key") ?? Option(options, "Idempotency-Key");
        if (idempotency is not null && (idempotency.Length > 256 || idempotency.Any(char.IsControl)))
            throw new ProviderRequestException("Invalid Jenova idempotency key.");
        return new(RequiredKey(credentials, Id), session, session is null ? "messages" : $"sessions/{Uri.EscapeDataString(session)}/messages", body, idempotency);
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, Turn turn, bool stream, CancellationToken ct)
    {
        using var request = NativeHttp.Post(turn.Path, turn.Body, NativeHttp.Bearer(turn.Key),
            turn.Idempotency is null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["Idempotency-Key"] = turn.Idempotency },
            Json, stream ? "text/event-stream" : "application/json");
        return await NativeHttp.SendAsync(client, request, ct);
    }

    private static async Task CancelAsync(HttpClient client, string key, Run run)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var request = NativeHttp.Post($"sessions/{Uri.EscapeDataString(run.Session!)}/cancel", new { run_id = run.Id },
            NativeHttp.Bearer(key), new Dictionary<string, string>(), Json, "application/json");
        try { using var response = await NativeHttp.SendAsync(client, request, timeout.Token); }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException) { /* Best effort; preserve cancellation. */ }
    }

    private async Task<OutputFile[]> FilesAsync(JsonElement raw, string key, CancellationToken ct, int prior = 0, int countLimit = 16)
    {
        using var assets = clients.CreateClient(Assets);
        var output = new List<OutputFile>();
        var remaining = 20 * 1024 * 1024 - prior;
        foreach (var file in Array(Property(raw, "files")))
        {
            if (String(file, "url") is not { Length: > 0 } url) continue;
            if (output.Count >= countLimit || remaining <= 0) throw new ProviderRequestException("Jenova files exceed the inline limit.", 413);
            var mime = String(file, "format")?.ToLowerInvariant() switch
            {
                "jpg" or "jpeg" => "image/jpeg", "png" => "image/png", "webp" => "image/webp", "pdf" => "application/pdf",
                "json" => "application/json", "csv" => "text/csv", "txt" or "md" or "log" => "text/plain", _ => "application/octet-stream"
            };
            var (data, mediaType) = await PublicMediaDelivery.DownloadAsync(assets, url, mime, remaining / 4 * 3, ct);
            var inline = $"data:{mediaType};base64,{data}";
            remaining -= inline.Length;
            if (remaining < 0) throw new ProviderRequestException("Jenova files exceed the inline limit.", 413);
            output.Add(new(inline, String(file, "name"), mediaType, NativeMediaOptions.SafeResult(file, key, url)));
        }
        return [.. output];
    }

    private static object Metadata(JsonElement raw, string key, Run run, string? eventName = null, IReadOnlyList<OutputFile>? files = null)
        => new { session_id = run.Session, run_id = run.Id, @event = eventName,
            raw = NativeMediaOptions.SafeMediaResult(raw, key, Array(Property(raw, "files")).Select(file => String(file, "url")).OfType<string>()), files };

    private static ResponseUsage? Usage(JsonElement raw) => Property(raw, "usage") is { ValueKind: JsonValueKind.Object } usage
        ? usage.Deserialize<ResponseUsage>(ResponseJson.Default) : null;
    private static string Status(string? status) => status switch { "queued" => "queued", "cancelled" => "cancelled", _ => "in_progress" };
    private static string? HeaderRun(HttpResponseMessage response) => response.Headers.TryGetValues("X-Run-Id", out var runIds) ? runIds.FirstOrDefault() : null;
    private static string? Option(IReadOnlyDictionary<string, JsonElement> values, string name) => !values.TryGetValue(name, out var value) ? null
        : value.ValueKind == JsonValueKind.String ? value.GetString() : throw new ProviderRequestException($"Jenova {name} must be a string.");
    private static string RequireHttps(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == "https" && uri.UserInfo.Length == 0
        ? url! : throw new ProviderRequestException("Jenova file inputs must use public HTTPS URLs.");
    private static CancellationTokenSource Deadline(CancellationToken ct, TimeSpan limit)
    { var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(limit); return timeout; }
    private sealed record Turn(string Key, string? Session, string Path, Dictionary<string, JsonElement> Body, string? Idempotency);
    private sealed record OutputFile(string Url, string? Name, string MediaType, JsonElement Raw);
    private sealed class Run(string? session, string? id)
    {
        internal string? Session = session, Id = id;
        internal bool Ended, Error;
        internal void Update(JsonElement raw) { Session = String(raw, "session_id") ?? Session; Id = String(raw, "run_id") ?? Id; }
    }
}
