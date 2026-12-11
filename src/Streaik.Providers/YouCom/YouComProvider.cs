using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.YouCom;

public static class YouComRegistration
{
    public static IServiceCollection AddYouCom(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, YouComProvider.Id, "https://api.you.com/");
        return services.AddProvider<YouComProvider>(YouComProvider.Id);
    }
}

internal sealed class YouComProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "youcom";
    private const string Research = "v1/research";
    private const string Frontier = "research-frontier";

    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct) => StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct);

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await foreach (var part in RunAsync(request, false, ct))
        {
            if (part is ResponseCompleted { Response: { } response }) return response;
            if (part is ResponseFailed { Response: { } failed }) return failed;
        }
        throw new IOException("You.com did not return a terminal response.");
    }

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => RunAsync(request, true, ct);

    private async IAsyncEnumerable<ResponseStreamPart> RunAsync(ResponseRequest request, bool streaming, [EnumeratorCancellation] CancellationToken ct)
    {
        var (model, path, body) = Prepare(request);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        var token = deadline.Token;
        var writer = new AgentResponses(model, Id);
        if (streaming) yield return writer.Created();
        var raw = await NativeHttp.PostAsync<object, JsonElement>(client, path, body, h => h.Add("X-API-Key", key), new Dictionary<string, string>(), Json, token);
        JsonElement? queued = null;
        string? taskId = null;
        if (model == Frontier && !HasOutput(raw))
        {
            queued = SafeResult(raw, key);
            taskId = String(raw, "task_id");
            if (!ValidTaskId(taskId)) throw new JsonException("You.com did not return a valid task ID.");
            var taskPath = $"{Research}/{taskId}";
            if (streaming) yield return writer.InProgress(new { task_id = taskId, task = queued });
            var streamUri = StreamUri(client.BaseAddress!, String(raw, "stream_url"), taskPath);
            JsonElement? terminal = null;
            await foreach (var progress in ReadProgressAsync(client, streamUri, key, token))
            {
                if (Terminal(progress)) { terminal = progress; break; }
                if (streaming) yield return writer.InProgress(new { task_id = taskId, progress = SafeResult(progress, key) });
            }
            var delay = TimeSpan.FromSeconds(2);
            while (terminal is null)
            {
                var poll = await NativeHttp.GetAsync<JsonElement>(client, taskPath, h => h.Add("X-API-Key", key), token);
                if (Terminal(poll)) { terminal = poll; break; }
                if (streaming) yield return writer.InProgress(new { task_id = taskId, progress = SafeResult(poll, key) });
                await Task.Delay(delay, token);
                delay = TimeSpan.FromSeconds(Math.Min(10, delay.TotalSeconds * 1.5));
            }
            raw = terminal.Value;
        }

        var safe = SafeResult(raw, key);
        var output = Property(safe, "output");
        if (output.ValueKind != JsonValueKind.Object) output = safe;
        var content = Property(output, "content");
        var text = model == "answer" ? String(safe, "answer") : content.ValueKind switch
        {
            JsonValueKind.String => content.GetString(), JsonValueKind.Undefined or JsonValueKind.Null => null, _ => content.GetRawText()
        };
        var metadata = new { task_id = taskId, task = queued, raw = safe, warnings = Optional(Property(safe, "warnings")),
            structured_output = content.ValueKind is JsonValueKind.Object or JsonValueKind.Array ? content : (JsonElement?)null };
        if (Failed(safe))
        {
            yield return writer.Failed(metadata, String(safe, "error") ?? $"You.com research ended with status '{String(safe, "status")}'.");
            yield break;
        }
        var annotations = Citations(safe, output, model == "answer", text?.Length ?? 0);
        if (text is not null || annotations.Length > 0)
        {
            if (streaming) foreach (var part in writer.Text(text ?? "", annotations)) yield return part;
            else writer.Add(writer.Message(text ?? "", annotations));
        }
        yield return writer.Finished(metadata);
    }

    private static (string Model, string Path, Dictionary<string, JsonElement> Body) Prepare(ResponseRequest request)
    {
        var model = request.Model?.ToLowerInvariant() ?? "";
        var answer = model == "answer";
        var finance = model is "finance-deep" or "finance-exhaustive";
        if (!answer && !finance && model is not ("research-lite" or "research-standard" or "research-deep" or "research-exhaustive" or Frontier))
            throw new ProviderRequestException("Unsupported You.com model.", 422);
        var latest = AgentResponses.LatestText(request);
        var body = AgentResponses.Options(request, Id);
        var field = answer ? "query" : "input";
        if (!body.ContainsKey(field))
        {
            var input = answer ? latest : ResearchPrompt(request, latest);
            if (string.IsNullOrWhiteSpace(input)) throw new ProviderRequestException("You.com requires text input.");
            Set(body, field, input);
        }
        if (!answer)
        {
            Set(body, "research_effort", model[(model.IndexOf('-') + 1)..]);
            if (!finance && !body.ContainsKey("output_schema") && request.Text is { } config
                && Property(Property(JsonSerializer.SerializeToElement(config, Json), "format"), "schema") is { ValueKind: JsonValueKind.Object } schema)
                Set(body, "output_schema", schema);
            if (model == Frontier) Set(body, "background", true);
        }
        return (model, answer ? "v1/answer" : finance ? "v1/finance_research" : Research, body);
    }

    private static string? ResearchPrompt(ResponseRequest request, string? latest)
    {
        if (request.Input?.Text is { } text) return text;
        var turns = (request.Input?.Items ?? []).OfType<ResponseInputMessage>().Select(message =>
            (Role: message.Role.ToString().ToLowerInvariant(), Text: message.Content.Text
                ?? string.Join('\n', (message.Content.Parts ?? []).Select(part => part switch { InputTextPart t => t.Text, OutputTextPart t => t.Text, _ => "" }))));
        var prompt = string.Join("\n\n", turns.Where(turn => !string.IsNullOrWhiteSpace(turn.Text)).Select(turn => $"{turn.Role}: {turn.Text}"));
        return string.IsNullOrWhiteSpace(request.Instructions) ? (prompt.Length == 0 ? latest : prompt)
            : $"system: {request.Instructions}\n\n{prompt}";
    }

    private static Uri StreamUri(Uri origin, string? candidate, string taskPath)
        => Uri.TryCreate(origin, candidate, out var uri) && candidate is { Length: > 0 } && uri.Scheme == origin.Scheme
            && uri.IdnHost == origin.IdnHost && uri.Port == origin.Port && uri.UserInfo.Length == 0
            ? uri : new Uri(origin, taskPath + "/stream");

    private static async IAsyncEnumerable<JsonElement> ReadProgressAsync(HttpClient client, Uri uri, string key, [EnumeratorCancellation] CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Add("X-API-Key", key);
        request.Headers.Accept.ParseAdd("text/event-stream");
        HttpResponseMessage response;
        try { response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct); }
        catch (HttpRequestException) { yield break; }
        using (response)
        {
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "text/event-stream") yield break;
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream);
            var frame = new List<string>();
            while (true)
            {
                string? line;
                try { line = await reader.ReadLineAsync(ct); }
                catch (IOException) { yield break; }
                if (line?.StartsWith("data:", StringComparison.Ordinal) == true) { frame.Add(line[5..].TrimStart(' ')); continue; }
                if ((line is null or "") && frame.Count > 0)
                {
                    var value = string.Join('\n', frame);
                    frame.Clear();
                    if (value == "[DONE]") yield break;
                    JsonElement parsed;
                    try { parsed = JsonSerializer.Deserialize<JsonElement>(value, Json); }
                    catch (JsonException) { continue; }
                    if (parsed.ValueKind == JsonValueKind.Object) yield return parsed;
                }
                if (line is null) yield break;
            }
        }
    }

    private static object[] Citations(JsonElement raw, JsonElement output, bool answer, int length)
    {
        var sources = answer ? Array(Property(raw, "citations")).Concat(Array(Property(Property(raw, "results"), "web"))) : Array(Property(output, "sources"));
        var urls = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<object>();
        foreach (var source in sources)
        {
            var url = String(source, "source") ?? String(source, "url");
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") || !urls.Add(url!)) continue;
            result.Add(new { type = "url_citation", url, title = String(source, "title") ?? url, start_index = 0, end_index = length });
        }
        return [.. result];
    }

    private static JsonElement? Optional(JsonElement value) => value.ValueKind == JsonValueKind.Undefined ? null : value;
    private static bool ValidTaskId(string? id) => id is { Length: > 0 and <= 200 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    private static bool HasOutput(JsonElement raw) => Property(raw, "output").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);
    private static bool Failed(JsonElement raw) => String(raw, "status")?.ToLowerInvariant() is "failed" or "cancelled" or "canceled";
    private static bool Terminal(JsonElement raw) => HasOutput(raw) || Failed(raw) || String(raw, "status")?.Equals("completed", StringComparison.OrdinalIgnoreCase) == true;
}
