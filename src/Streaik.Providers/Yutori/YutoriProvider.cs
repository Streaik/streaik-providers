using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.Yutori;

public static class YutoriRegistration
{
    public static IServiceCollection AddYutori(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, YutoriProvider.Id, "https://api.yutori.com/");
        return services.AddProvider<YutoriProvider>(YutoriProvider.Id);
    }
}

internal sealed class YutoriProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "yutori";
    internal const string ReceiptPrefix = "yutori-task-";
    internal const string TrajectoryTool = "yutori_trajectory_screenshot";

    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct) => StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct);

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await foreach (var part in RunAsync(request, false, ct))
        {
            if (part is ResponseCompleted { Response: { } response }) return response;
            if (part is ResponseFailed { Response: { } failed }) return failed;
        }
        throw new IOException("Yutori did not return a terminal response.");
    }

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => RunAsync(request, true, ct);

    private async IAsyncEnumerable<ResponseStreamPart> RunAsync(ResponseRequest request, bool streaming, [EnumeratorCancellation] CancellationToken ct)
    {
        var (model, path, body, resume) = Prepare(request);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        var token = deadline.Token;
        var created = resume is null
            ? await NativeHttp.PostAsync<object, JsonElement>(client, path, body, NativeKey, new Dictionary<string, string>(), Json, token)
            : await NativeHttp.GetAsync<JsonElement>(client, $"{path}/{resume}", NativeKey, token);
        var id = String(created, "task_id");
        if (!ValidId(id) || resume is not null && id != resume) throw new JsonException("Yutori did not return the expected task ID.");
        var taskPath = $"{path}/{id}";
        var writer = new AgentResponses(model, Id, $"resp_yutori_{model}_{id}");
        var receiptId = $"{ReceiptPrefix}{model}-{id}";
        var toolName = $"yutori_{model}";
        var args = SafeResult(AgentWireMetadata.Safe(JsonSerializer.SerializeToElement(body, Json)), key);
        var toolsIndex = writer.NextIndex;
        var safeCreated = SafeResult(created, key);
        if (streaming)
        {
            yield return writer.Created();
            yield return writer.StartTool(new() { Id = receiptId, Name = toolName, ServerLabel = Id, Arguments = args.GetRawText(), Status = "in_progress" });
            yield return writer.InProgress(new { task_id = id, task = safeCreated });
        }

        var raw = created;
        var status = Status(raw);
        while (status is not ("succeeded" or "failed" or "cancelled" or "canceled" or "rejected"))
        {
            raw = await NativeHttp.GetAsync<JsonElement>(client, taskPath, NativeKey, token);
            if (String(raw, "task_id") != id) throw new JsonException("Yutori returned a different task ID.");
            status = Status(raw);
            if (status is "succeeded" or "failed" or "cancelled" or "canceled" or "rejected") break;
            if (streaming) yield return writer.InProgress(new { task_id = id, progress = SafeResult(raw, key) });
            await Task.Delay(TimeSpan.FromSeconds(1), token);
        }

        var safe = SafeResult(raw, key);
        var failed = status != "succeeded";
        var receipt = AgentWireMetadata.Activity(Id, receiptId, toolName, safe, args, failed);
        if (streaming) yield return writer.EndTool(toolsIndex, receipt);
        else writer.Add(receipt);

        var structured = Property(safe, "structured_result");
        var text = String(safe, "result") ?? (structured.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? null : structured.GetRawText());
        var annotations = Citations(safe, text?.Length ?? 0);
        if (text is not null || annotations.Length > 0)
        {
            if (streaming) foreach (var part in writer.Text(text ?? "", annotations)) yield return part;
            else writer.Add(writer.Message(text ?? "", annotations));
        }

        JsonElement? trajectory = null;
        if (!failed && model == "browser")
        {
            try { trajectory = SafeResult(await NativeHttp.GetAsync<JsonElement>(client, taskPath + "/trajectory?output_type=json", NativeKey, token), key); }
            catch (Exception error) when (error is HttpRequestException or JsonException or IOException) { /* Screenshots are optional. */ }
            if (trajectory is { } data)
            {
                var index = 0;
                foreach (var step in Array(Property(data, "steps")))
                {
                    ++index;
                    if (String(step, "image") is not { Length: > 0 } image) continue;
                    const string prefix = "data:image/webp;base64,";
                    if (image.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && !image.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                    var url = image.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? image : prefix + image;
                    var stepNumber = Property(step, "step") is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out var stepIndex) ? stepIndex : index;
                    var filename = $"yutori-{id}-step-{stepNumber:D3}.webp";
                    var file = JsonSerializer.SerializeToElement(new { url, media_type = "image/webp", filename, step = stepNumber, raw = step }, Json);
                    var artifact = AgentWireMetadata.Activity(Id, $"{receiptId}-screenshot-{index}", TrajectoryTool, file);
                    if (streaming) foreach (var part in writer.Tool(artifact)) yield return part;
                    else writer.Add(artifact);
                }
            }
        }

        var metadata = new { task_id = id, status, task_type = model, created = safeCreated, raw = safe, trajectory,
            structured_result = structured.ValueKind == JsonValueKind.Undefined ? null : (JsonElement?)structured };
        if (failed) yield return writer.Failed(metadata, String(safe, "rejection_reason") ?? $"Yutori task ended with status '{status}'.");
        else yield return writer.Finished(metadata);

        void NativeKey(System.Net.Http.Headers.HttpRequestHeaders headers) => headers.Add("X-API-Key", key);
    }

    private static (string Model, string Path, Dictionary<string, JsonElement> Body, string? Resume) Prepare(ResponseRequest request)
    {
        var model = request.Model?.ToLowerInvariant() switch
        {
            "research" => "research", "browser" or "browsing" => "browser",
            _ => throw new ProviderRequestException("Unsupported Yutori model.", 422)
        };
        var body = AgentResponses.Options(request, Id);
        var path = model == "browser" ? "v1/browsing/tasks" : "v1/research/tasks";
        if (body.Remove("task_id", out var existing))
        {
            var resume = existing.ValueKind == JsonValueKind.String ? existing.GetString() : null;
            if (!ValidId(resume)) throw new ProviderRequestException("Invalid Yutori task ID.");
            if (request.Tools?.Any() == true) throw new ProviderRequestException("Yutori does not accept client tools.", 422);
            return (model, path, [], resume);
        }
        var prompt = AgentResponses.LatestText(request) ?? request.Instructions;
        var field = model == "browser" ? "task" : "query";
        if (!body.ContainsKey(field))
        {
            if (string.IsNullOrWhiteSpace(prompt)) throw new ProviderRequestException("Yutori requires a task prompt.");
            Set(body, field, prompt);
        }
        if (model == "browser" && (!body.TryGetValue("start_url", out var start) || start.ValueKind != JsonValueKind.String
            || !Uri.TryCreate(start.GetString(), UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")))
            throw new ProviderRequestException("Yutori browsing requires the native start_url option (HTTP or HTTPS).");
        if (!body.ContainsKey("output_schema") && request.Text is { } config
            && Property(Property(JsonSerializer.SerializeToElement(config, Json), "format"), "schema") is { ValueKind: JsonValueKind.Object } schema)
            Set(body, "output_schema", schema);
        return (model, path, body, null);
    }

    private static object[] Citations(JsonElement raw, int length)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<object>();
        Add(String(raw, "view_url"), "Yutori task");
        foreach (var citation in Array(Property(raw, "updates")).SelectMany(update => Array(Property(update, "citations"))))
            Add(String(citation, "url"), String(citation, "title") ?? String(citation, "id"));
        return [.. result];

        void Add(string? url, string? title)
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" && seen.Add(url!))
                result.Add(new { type = "url_citation", url, title = title ?? url, start_index = 0, end_index = length });
        }
    }

    private static bool ValidId(string? id) => id is { Length: > 0 and <= 200 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    private static string Status(JsonElement raw) => String(raw, "status")?.ToLowerInvariant() ?? "queued";
}
