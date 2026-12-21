using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.Valyu;

public static class ValyuRegistration
{
    public static IServiceCollection AddValyu(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ValyuProvider.Id, "https://api.valyu.ai/v1/");
        PublicMediaDelivery.AddClient(services, ValyuProvider.Assets);
        return services.AddProvider<ValyuProvider>(ValyuProvider.Id);
    }
}

internal sealed class ValyuProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "valyu", Assets = "valyu-assets";
    private const string Tasks = "deepresearch/tasks";
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "query", "mode", "search_type", "stream", "previous_response_id", "conversation" };

    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct) => StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct);

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await foreach (var part in RunAsync(request, false, ct))
        {
            if (part is ResponseCompleted { Response: { } result }) return result;
            if (part is ResponseFailed { Response: { } failed }) return failed;
        }
        throw new IOException("Valyu did not return a terminal result.");
    }

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => RunAsync(request, true, ct);

    private async IAsyncEnumerable<ResponseStreamPart> RunAsync(ResponseRequest request, bool streaming, [EnumeratorCancellation] CancellationToken ct)
    {
        var model = request.Model?.ToLowerInvariant() ?? "";
        var answer = model is "answer/all" or "answer/web" or "answer/proprietary" or "answer/news";
        if (!answer && model is not ("deepresearch/fast" or "deepresearch/standard" or "deepresearch/heavy" or "deepresearch/max"))
            throw new ProviderRequestException("Select a Valyu Answer or DeepResearch model.", 422);
        var query = AgentResponses.LatestText(request);
        if (string.IsNullOrWhiteSpace(query)) throw new ProviderRequestException("Valyu requires a text query.", 422);
        var context = (request.Input?.Items ?? []).OfType<ResponseInputMessage>().ToArray();
        if (context.Length > 1 || !string.IsNullOrWhiteSpace(request.Instructions))
        {
            var history = context.Select(turn => $"{turn.Role.ToString().ToLowerInvariant()}: {turn.Content.Text ?? string.Join('\n', (turn.Content.Parts ?? []).Select(p => p switch { InputTextPart t => t.Text, OutputTextPart t => t.Text, _ => "" }))}");
            query = string.Join("\n\n", new[] { request.Instructions }.Concat(context.Length == 0 ? [query] : history).Where(s => !string.IsNullOrWhiteSpace(s)));
        }
        var kind = model[(model.IndexOf('/') + 1)..];
        var body = Read(Id, request.AdditionalProperties, Controls, legacyMetadata: true);
        Set(body, "query", query);
        Set(body, answer ? "search_type" : "mode", kind);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(20));
        var token = timeout.Token;
        var wire = new AgentResponses(model, Id);
        if (streaming) yield return wire.Created();

        if (answer)
        {
            using var outbound = NativeHttp.Post("answer", body, Auth(key), new Dictionary<string, string>(), Json, "text/event-stream");
            using var response = await NativeHttp.SendAsync(client, outbound, token);
            var text = new StringBuilder();
            var events = new List<JsonElement>();
            var sources = new List<JsonElement>();
            var native = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            var started = false;
            var size = 0;
            await foreach (var (eventName, data) in NativeHttp.ReadNamedSseAsync(response, token))
            {
                if (data.Equals("[DONE]", StringComparison.OrdinalIgnoreCase)) break;
                if ((size += data.Length) > 8 * 1024 * 1024) throw new IOException("Valyu answer exceeds the event size limit.");
                var frame = SafeResult(JsonSerializer.Deserialize<JsonElement>(data), key);
                if (frame.ValueKind != JsonValueKind.Object) continue;
                events.Add(frame);
                foreach (var field in frame.EnumerateObject()) native[field.Name] = field.Value;
                sources.AddRange(Array(Property(frame, "search_results")));
                if (eventName == "error" || Property(frame, "success").ValueKind == JsonValueKind.False || String(frame, "error") is { Length: > 0 })
                {
                    yield return wire.Failed(new { search_type = kind, raw = native, events }, String(frame, "error") ?? "Valyu Answer failed.");
                    yield break;
                }
                var choices = Array(Property(frame, "choices"));
                var delta = String(frame, "content") ?? String(Property(choices.FirstOrDefault(), "delta"), "content");
                if (string.IsNullOrEmpty(delta)) continue;
                text.Append(delta);
                if (!streaming) continue;
                if (!started)
                {
                    started = true;
                    foreach (var part in wire.StartText()) yield return part;
                }
                yield return wire.TextDelta(0, delta);
            }
            if (events.Count == 0) throw new IOException("Valyu returned no answer events.");
            var annotations = Citations(sources, text.Length);
            if (started) foreach (var part in wire.EndText(0, text.ToString(), annotations)) yield return part;
            else if (!streaming) wire.Add(wire.Message(text.ToString(), annotations));
            else if (annotations.Length != 0) foreach (var part in wire.Text("", annotations)) yield return part;
            yield return wire.Finished(new { search_type = kind, raw = native, events, sources }, Usage(native.GetValueOrDefault("ai_usage")));
            yield break;
        }

        var created = await NativeHttp.PostAsync<object, JsonElement>(client, Tasks, body, Auth(key), new Dictionary<string, string>(), Json, token);
        if (String(created, "deepresearch_id") is not { Length: > 0 and <= 200 } taskId || !taskId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new JsonException("Valyu returned an invalid research task ID.");
        var task = $"{Tasks}/{taskId}";
        ResponseStreamPart terminal;
        try
        {
            JsonElement raw;
            string? status;
            while (true)
            {
                raw = SafeResult(await NativeHttp.GetAsync<JsonElement>(client, task + "/status", Auth(key), token), key);
                status = String(raw, "status");
                if (status is "completed" or "failed" or "cancelled" or "canceled") break;
                if (streaming) yield return wire.InProgress(new { deepresearch_id = taskId, raw });
                await Task.Delay(TimeSpan.FromMilliseconds(1200), token);
            }
            var files = FileUrls(raw).ToArray();
            var safe = SafeMediaResult(raw, key, files.Select(file => file.Url));
            var metadata = new { deepresearch_id = taskId, mode = kind, task = SafeResult(created, key), raw = safe };
            var usage = Usage(Property(raw, "ai_usage"));
            if (status == "completed")
            {
                var output = Property(raw, "output");
                var text = output.ValueKind switch { JsonValueKind.String => output.GetString()!, JsonValueKind.Null or JsonValueKind.Undefined => "", _ => output.GetRawText() };
                var annotations = Citations(Array(Property(raw, "sources")), text.Length);
                if (streaming) foreach (var part in wire.Text(text, annotations)) yield return part;
                else wire.Add(wire.Message(text, annotations));
                await foreach (var item in FilesAsync(files, token))
                {
                    if (streaming) foreach (var part in wire.Tool(item)) yield return part;
                    else wire.Add(item);
                }
                terminal = wire.Finished(metadata, usage);
            }
            else terminal = wire.Failed(metadata, String(raw, "error") ?? $"Valyu research ended with status '{status}'.", usage);
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var delete = new HttpRequestMessage(HttpMethod.Delete, task + "/delete");
            Auth(key)(delete.Headers);
            try { using var response = await client.SendAsync(delete, HttpCompletionOption.ResponseHeadersRead, cleanup.Token); }
            catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException) { }
        }
        yield return terminal;
    }

    private static IEnumerable<(string Url, string? Type)> FileUrls(JsonElement raw)
    {
        if (String(raw, "pdf_url") is { Length: > 0 } pdf) yield return (pdf, "pdf");
        foreach (var file in Array(Property(raw, "deliverables")))
            if (String(file, "url") is { Length: > 0 } url) yield return (url, String(file, "type"));
        foreach (var image in Array(Property(raw, "images")))
            if (String(image, "image_url") is { Length: > 0 } url) yield return (url, "png");
    }

    private async IAsyncEnumerable<ResponseMcpCallItem> FilesAsync(IEnumerable<(string Url, string? Type)> files, [EnumeratorCancellation] CancellationToken ct)
    {
        using var assets = clients.CreateClient(Assets);
        var remaining = 10 * 1024 * 1024;
        foreach (var (url, type) in files.DistinctBy(file => file.Url).Take(16))
        {
            if (remaining <= 0) yield break;
            var fallback = type switch
            {
                "pdf" => "application/pdf", "png" => "image/png", "csv" => "text/csv",
                "xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                "pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
                "docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document", _ => "application/octet-stream"
            };
            (string Data, string Mime) file;
            try { file = await PublicMediaDelivery.DownloadAsync(assets, url, fallback, remaining, ct); }
            catch (Exception e) when (!ct.IsCancellationRequested && e is (IOException or HttpRequestException or ProviderRequestException)) { continue; }
            remaining -= file.Data.Length / 4 * 3 - (file.Data.EndsWith("==") ? 2 : file.Data.EndsWith('=') ? 1 : 0);
            var details = JsonSerializer.SerializeToElement(new { type, media_type = file.Mime }, Json);
            yield return AgentWireMetadata.Activity(Id, $"valyu-file-{Guid.NewGuid():N}", "download_file", AgentWireMetadata.InlineFile(Id, file.Data, file.Mime, details));
        }
    }

    private static object[] Citations(IEnumerable<JsonElement> sources, int length) => sources
        .Where(item => Uri.TryCreate(String(item, "url"), UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0)
        .DistinctBy(item => String(item, "url"), StringComparer.Ordinal).Select(item => (object)new
        { type = "url_citation", url = String(item, "url"), title = String(item, "title") ?? String(item, "url"), start_index = 0, end_index = length }).ToArray();

    private static ResponseUsage? Usage(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;
        var input = CountToken(item, "input_tokens");
        var output = CountToken(item, "output_tokens");
        return new() { InputTokens = input, OutputTokens = output, TotalTokens = (int)Math.Min(int.MaxValue, (long)input + output) };
    }

    private static Action<System.Net.Http.Headers.HttpRequestHeaders> Auth(string key) => headers => headers.Add("X-API-Key", key);

    private static int CountToken(JsonElement item, string field)
        => Property(item, field) is { ValueKind: JsonValueKind.Number } n && n.TryGetInt32(out var count) && count >= 0 ? count : 0;
}
