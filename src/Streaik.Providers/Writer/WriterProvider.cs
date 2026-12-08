using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class WriterRegistration
{
    public static IServiceCollection AddWriter(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, WriterProvider.Id, "https://api.writer.com/v1/");
        PublicMediaDelivery.AddClient(services, WriterProvider.Attachments);
        return services.AddProvider<WriterProvider>(WriterProvider.Id);
    }
}

internal sealed class WriterProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "writer";
    internal const string Attachments = "writer-attachments";
    private const string AgentPrefix = "agent/", Graph = "knowledge-graph";
    private const int FileLimit = 25 * 1024 * 1024;

    protected override string ChatEndpointPath => "chat";

    internal static bool IsAgent(string model) => model.StartsWith(AgentPrefix, StringComparison.OrdinalIgnoreCase);
    internal static bool UsesResponses(string model) => IsAgent(model) || model.Equals(Graph, StringComparison.OrdinalIgnoreCase)
        || model.StartsWith(Graph + "/", StringComparison.OrdinalIgnoreCase);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = CreateClient();
        var catalog = await NativeHttp.GetAsync<JsonElement>(client, "models", Bearer(key), ct);
        foreach (var row in Array(Property(catalog, "models")))
            if (String(row, "id") is { Length: > 0 } id)
                yield return new() { Id = id, Name = String(row, "name") ?? id, OwnedBy = "Writer", Type = "language", Created = ProviderModelJson.ReadCreated(row) };

        foreach (var isAgent in new[] { true, false })
            foreach (var resource in await ResourcesAsync(client, key, isAgent, ct))
                yield return new() { Id = (isAgent ? AgentPrefix : Graph + "/") + resource.Slug, Name = resource.Name,
                    Description = String(resource.Body, "description"), OwnedBy = "Writer", Type = "language",
                    Created = ProviderModelJson.ReadCreated(resource.Body), Tags = isAgent ? ["agent", "async"] : ["knowledge-graph", "rag"] };
        yield return new() { Id = Graph, Name = "Writer Knowledge Graph", OwnedBy = "Writer", Type = "language", Tags = ["knowledge-graph", "rag"] };
    }

    private static async Task<Resource[]> ResourcesAsync(HttpClient client, string key, bool agent, CancellationToken ct)
    {
        var path = agent ? "applications?limit=100&type=generation" : "graphs?limit=100";
        var rows = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? after = null;
        do
        {
            var page = await NativeHttp.GetAsync<JsonElement>(client, after is null ? path : path + "&after=" + Uri.EscapeDataString(after), Bearer(key), ct);
            foreach (var row in Array(Property(page, "data")))
                if (String(row, "id") is { Length: > 0 } id) rows.TryAdd(id, row);
            if (Property(page, "has_more").ValueKind != JsonValueKind.True) break;
            after = String(page, "last_id");
            if (string.IsNullOrEmpty(after) || !cursors.Add(after) || cursors.Count >= 100)
                throw new JsonException("Writer catalog pagination did not complete.");
        } while (true);

        return rows.Select(pair => new Resource(pair.Key, String(pair.Value, "name") ?? pair.Key, "", pair.Value))
            .GroupBy(row => Slug(row.Name), StringComparer.Ordinal)
            .SelectMany(group => group.Select(row => row with { Slug = group.Key + (group.Count() == 1 ? "" : "-" + row.Id[..Math.Min(8, row.Id.Length)]) }))
            .ToArray();
    }

    private static string Slug(string name)
    {
        var result = new StringBuilder();
        foreach (var c in name.ToLowerInvariant())
            if (char.IsLetterOrDigit(c)) result.Append(c);
            else if (result.Length > 0 && result[^1] != '-') result.Append('-');
        var slug = result.ToString().TrimEnd('-');
        return slug.Length == 0 ? "resource" : slug;
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        ResponseResult? result = null;
        await foreach (var part in RunAsync(request, false, headers, ct))
            if (part is ResponseCompleted completed) result = completed.Response;
            else if (part is ResponseFailed failed) result = failed.Response;
        return result ?? throw new IOException("Writer did not complete the turn.");
    }

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => RunAsync(request, true, headers, ct);

    private async IAsyncEnumerable<ResponseStreamPart> RunAsync(ResponseRequest request, bool stream, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var model = request.Model ?? "";
        var agent = IsAgent(model);
        if (!UsesResponses(model)) throw new ProviderRequestException("Unknown Writer application or graph model.");
        var prompt = Prompt(request, agent);
        var payload = AgentResponses.Options(request, Id);
        var key = ApiKey();
        using var client = CreateClient();
        var turn = new AgentResponses(model, Id);
        if (stream) yield return turn.Created();
        var answer = new StringBuilder();
        object metadata;
        if (agent)
        {
            var target = model[AgentPrefix.Length..];
            var app = Find(await ResourcesAsync(client, key, true, ct), target);
            var interval = ReadInt(payload, "poll_interval_ms", 1000, 250, 30000);
            var timeout = ReadInt(payload, "poll_timeout_seconds", 600, 5, 3600);
            var options = payload.Remove("inputs", out var specified) && specified.ValueKind != JsonValueKind.Null ? specified : default;
            if (options.ValueKind is not (JsonValueKind.Object or JsonValueKind.Undefined)) throw new ProviderRequestException("Writer inputs must be an object.");
            var temporary = new List<string>();
            try
            {
                var inputs = await AppInputsAsync(request, app, options, prompt, client, key, temporary, ct);
                NativeMediaOptions.Set(payload, "inputs", inputs);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(timeout));
                var job = await NativeHttp.PostAsync<object, JsonElement>(client, $"applications/{Segment(app.Id)}/jobs", payload, Bearer(key), headers, Json, deadline.Token);
                var jobId = String(job, "id") ?? throw new JsonException("Writer returned no job ID.");
                while (true)
                {
                    metadata = new { kind = "agent", application_id = app.Id, job = NativeMediaOptions.SafeResult(job, key) };
                    var status = String(job, "status")?.ToLowerInvariant();
                    if (status == "completed") { answer.Append(String(Property(job, "data"), "suggestion")); break; }
                    if (status is "failed" or "cancelled" or "canceled")
                    {
                        yield return turn.Failed(metadata, "Writer application job did not succeed.");
                        yield break;
                    }
                    if (stream) yield return turn.InProgress(metadata);
                    await Task.Delay(interval, deadline.Token);
                    job = await NativeHttp.GetAsync<JsonElement>(client, $"applications/jobs/{Segment(jobId)}", Bearer(key), deadline.Token);
                }
            }
            finally
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                foreach (var file in temporary)
                    try
                    {
                        using var delete = new HttpRequestMessage(HttpMethod.Delete, $"files/{Segment(file)}");
                        Bearer(key)(delete.Headers);
                        using var ignored = await client.SendAsync(delete, cleanup.Token);
                    }
                    catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { }
            }
        }
        else
        {
            if (string.IsNullOrWhiteSpace(prompt)) throw new ProviderRequestException("Writer Knowledge Graph requires a question.");
            var ids = Array(payload.GetValueOrDefault("graph_ids")).Where(id => id.ValueKind == JsonValueKind.String)
                .Select(id => id.GetString()!).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToArray();
            if (ids.Length == 0 && model.StartsWith(Graph + "/", StringComparison.OrdinalIgnoreCase))
            {
                var target = model[(Graph.Length + 1)..];
                ids = [Guid.TryParse(target, out _) ? target : Find(await ResourcesAsync(client, key, false, ct), target).Id];
            }
            if (ids.Length == 0) throw new ProviderRequestException("Writer requires at least one graph ID.");
            NativeMediaOptions.Set(payload, "graph_ids", ids);
            NativeMediaOptions.Set(payload, "question", prompt);
            NativeMediaOptions.Set(payload, "stream", stream);
            using var question = new HttpRequestMessage(HttpMethod.Post, "graphs/question") { Content = JsonContent.Create(payload, options: Json) };
            Bearer(key)(question.Headers);
            NativeHttp.ApplyHeaders(question, headers);
            question.Headers.Accept.ParseAdd(stream ? "text/event-stream" : "application/json");
            using var response = await NativeHttp.SendAsync(client, question, ct);
            if (stream && response.Content.Headers.ContentType?.MediaType == "text/event-stream")
            {
                var index = turn.NextIndex;
                foreach (var part in turn.StartText()) yield return part;
                var events = new List<JsonElement>();
                await foreach (var evt in NativeHttp.ReadSseAsync<JsonElement>(response, Json, _ => false, ct, () => events.Count > 0))
                {
                    if (events.Count >= 4096) throw new IOException("Writer graph stream exceeded the event limit.");
                    events.Add(NativeMediaOptions.SafeResult(evt, key));
                    if (String(evt, "answer") is not { Length: > 0 } text) continue;
                    var delta = text.StartsWith(answer.ToString(), StringComparison.Ordinal) ? text[answer.Length..] : text;
                    answer.Append(delta);
                    if (delta.Length > 0) yield return turn.TextDelta(index, delta);
                }
                foreach (var part in turn.EndText(index, answer.ToString())) yield return part;
                yield return turn.Finished(new { kind = Graph, graph_ids = ids, events });
                yield break;
            }
            var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
            answer.Append(String(raw, "answer") ?? throw new JsonException("Writer returned no graph answer."));
            metadata = new { kind = Graph, graph_ids = ids, raw = NativeMediaOptions.SafeResult(raw, key) };
        }
        if (stream)
            foreach (var part in turn.Text(answer.ToString())) yield return part;
        else turn.Add(turn.Message(answer.ToString()));
        yield return turn.Finished(metadata);
    }

    private async Task<List<object>> AppInputsAsync(ResponseRequest request, Resource app, JsonElement options, string prompt, HttpClient client,
        string key, List<string> temporary, CancellationToken ct)
    {
        var parts = (request.Input?.Items ?? []).OfType<ResponseInputMessage>().Where(message => message.Role == ResponseRole.User)
            .SelectMany(message => message.Content.Parts ?? []).OfType<InputFilePart>();
        var files = new List<string>();
        foreach (var part in parts)
        {
            if (part.FileId is { Length: > 0 } id) { files.Add(id); continue; }
            EmbeddedAttachment file;
            if (part.FileUrl is { Length: > 0 } link)
            {
                using var delivery = CreateClient(Attachments);
                using var download = new HttpRequestMessage(HttpMethod.Get, PublicMediaDelivery.RequirePublicHttpsUri(link));
                using var asset = await NativeHttp.SendAsync(delivery, download, ct);
                if (asset.Content.Headers.ContentLength > FileLimit) throw TooLarge();
                await using var body = await asset.Content.ReadAsStreamAsync(ct);
                file = EmbeddedAttachment.FromBase64(await BoundedBase64Async(body, FileLimit, ct), asset.Content.Headers.ContentType?.MediaType, part.Filename);
            }
            else if (part.FileData is { Length: > 0 } data)
            {
                if (data.Length > FileLimit * 4L / 3 + 256) throw TooLarge();
                file = data.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? EmbeddedAttachment.FromDataUrl(data, part.Filename)
                    : EmbeddedAttachment.FromBase64(data, null, part.Filename);
            }
            else throw new ProviderRequestException("Writer needs a file ID, inline data, or a public HTTPS file URL.");
            if (file.Bytes.Length > FileLimit) throw TooLarge();
            using var upload = new HttpRequestMessage(HttpMethod.Post, "files") { Content = new ByteArrayContent(file.Bytes) };
            upload.Content.Headers.ContentType = new MediaTypeHeaderValue(file.MediaType);
            upload.Content.Headers.ContentDisposition = new("attachment") { FileNameStar = file.Filename };
            Bearer(key)(upload.Headers);
            using var response = await NativeHttp.SendAsync(client, upload, ct);
            var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
            var uploaded = String(raw, "id") ?? throw new JsonException("Writer returned no file ID.");
            _ = Segment(uploaded);
            temporary.Add(uploaded);
            files.Add(uploaded);
        }

        var inputs = new List<object>();
        foreach (var field in Array(Property(app.Body, "inputs")))
        {
            if (String(field, "name") is not { Length: > 0 } name) continue;
            object? value = null;
            var supplied = options.ValueKind == JsonValueKind.Object
                ? options.EnumerateObject().FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) : default;
            if (supplied.Value.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)) value = supplied.Value;
            else if (String(field, "input_type") is "file" or "media" && files.Count > 0) { value = files.ToArray(); files.Clear(); }
            else if (String(field, "input_type") is null or "text" or "dropdown" && !string.IsNullOrWhiteSpace(prompt)) { value = new[] { prompt }; prompt = ""; }
            if ((value is null || value is JsonElement { ValueKind: JsonValueKind.Array } array && array.GetArrayLength() == 0)
                && Property(field, "required").ValueKind == JsonValueKind.True)
                throw new ProviderRequestException("A required Writer application input is missing.");
            if (value is not null) inputs.Add(new { id = name, value });
        }
        if (options.ValueKind == JsonValueKind.Object)
        {
            var known = Array(Property(app.Body, "inputs")).Select(x => String(x, "name")).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var field in options.EnumerateObject())
                if (!known.Contains(field.Name)) inputs.Add(new { id = field.Name, value = field.Value });
        }
        return inputs;
    }

    private static string Prompt(ResponseRequest request, bool agent)
    {
        var choice = request.ToolChoice is JsonElement { ValueKind: JsonValueKind.String } raw ? raw.GetString() : request.ToolChoice as string;
        if (request.Tools?.Count > 0 || request.ToolChoice is not null && choice is not ("auto" or "none"))
            throw new ProviderRequestException("Writer applications and Knowledge Graphs use their own configured tools.", 422);
        if (request.Input?.Text is { } text) return text;
        var parts = (request.Input?.Items ?? []).OfType<ResponseInputMessage>().Where(message => message.Role == ResponseRole.User)
            .SelectMany(message => message.Content.Text is { } content ? new ResponseContentPart[] { new InputTextPart(content) } : message.Content.Parts ?? []);
        return string.Join('\n', parts.Select(part => part switch
        {
            InputTextPart value => value.Text, InputFilePart when agent => null,
            _ => throw new ProviderRequestException("Unsupported Writer input part.", 422)
        }).Where(value => !string.IsNullOrWhiteSpace(value)));
    }

    private static int ReadInt(Dictionary<string, JsonElement> options, string name, int fallback, int min, int max)
        => !options.Remove(name, out var value) ? fallback : value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? Math.Clamp(number, min, max) : throw new ProviderRequestException($"Writer {name} must be an integer.");
    private static Resource Find(Resource[] rows, string target) => rows.FirstOrDefault(row => row.Slug.Equals(target, StringComparison.OrdinalIgnoreCase)
        || row.Id.Equals(target, StringComparison.OrdinalIgnoreCase)) ?? throw new ProviderRequestException("Unknown Writer resource.", 404);
    private static string Segment(string id) => id is not ("." or "..") && id.Length is > 0 and <= 256 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
        ? Uri.EscapeDataString(id) : throw new JsonException("Writer returned an invalid resource ID.");
    private static ProviderRequestException TooLarge() => new("Writer attachment exceeds the inline size limit.", 413);
    private sealed record Resource(string Id, string Name, string Slug, JsonElement Body);
}
