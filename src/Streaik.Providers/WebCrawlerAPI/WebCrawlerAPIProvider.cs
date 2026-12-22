using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.WebCrawlerAPI;

public static class WebCrawlerAPIRegistration
{
    public static IServiceCollection AddWebCrawlerAPI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, WebCrawlerAPIProvider.Id, "https://api.webcrawlerapi.com/v1/");
        return services.AddProvider<WebCrawlerAPIProvider>(WebCrawlerAPIProvider.Id);
    }
}

internal sealed class WebCrawlerAPIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IResponsesProvider, IModelListingProvider, INativeChatOptionsProvider
{
    internal const string Id = "webcrawlerapi";
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
        { "model", "stream", "tools", "tool_choice", "pollIntervalSeconds", "pollTimeoutSeconds", "pollMaxAttempts" };

    public bool UsesScopedChatOptions => true;

    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct) => StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct);

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await foreach (var part in RunAsync(request, false, ct))
        {
            if (part is ResponseCompleted { Response: { } completed }) return completed;
            if (part is ResponseFailed { Response: { } failed }) return failed;
        }
        throw new IOException("WebCrawlerAPI did not return a terminal result.");
    }

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => RunAsync(request, true, ct);

    private async IAsyncEnumerable<ResponseStreamPart> RunAsync(ResponseRequest request, bool stream, [EnumeratorCancellation] CancellationToken ct)
    {
        var payload = Prepare(request);
        var key = RequiredKey(credentials, Id);
        var auth = NativeHttp.Bearer(key);
        using var client = clients.CreateClient(Id);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        var token = deadline.Token;
        var run = await NativeHttp.PostAsync<Dictionary<string, JsonElement>, JsonElement>(client, "agent", payload, auth,
            new Dictionary<string, string>(), Json, token);
        var runId = RunId(run);
        var status = Status(run);
        var writer = new AgentResponses(request.Model!, Id);
        if (stream)
        {
            yield return writer.Created();
            if (!Terminal(status)) yield return writer.InProgress(RunMetadata(run, key));
        }
        while (!Terminal(status))
        {
            await Task.Delay(TimeSpan.FromSeconds(2), token);
            var next = await NativeHttp.GetAsync<JsonElement>(client, $"agent/job/{Uri.EscapeDataString(runId)}", auth, token, Json);
            if (RunId(next) != runId) throw new JsonException("WebCrawlerAPI returned a different job ID.");
            var nextStatus = Status(next);
            if (stream && !Terminal(nextStatus) && (status != nextStatus || String(run, "updated_at") != String(next, "updated_at")))
                yield return writer.InProgress(RunMetadata(next, key));
            (run, status) = (next, nextStatus);
        }

        var metadata = RunMetadata(run, key);
        var raw = metadata["raw"];
        ResponseResult result;
        if (status == "failed" || Property(raw, "success").ValueKind == JsonValueKind.False)
        {
            result = writer.Result("failed", metadata);
            result.Error = new() { Code = "webcrawlerapi_run_failed", Message = String(raw, "error") ?? String(raw, "error_reason") ?? "WebCrawlerAPI job failed." };
        }
        else
        {
            var data = Property(raw, "data");
            var text = data.ValueKind switch
            {
                JsonValueKind.Null or JsonValueKind.Undefined => "",
                JsonValueKind.String => data.GetString()!,
                _ => String(data, "answer") ?? $"```json\n{data.GetRawText()}\n```"
            };
            var sources = Sources(raw, text.Length);
            if (text.Length != 0 || sources.Length != 0)
            {
                if (stream) foreach (var part in writer.Text(text, sources)) yield return part;
                else writer.Add(writer.Message(text, sources));
            }
            result = writer.Complete(metadata);
        }
        if (ReportedProviderCost.Amount(Property(raw, "balance_used_usd")) is { } cost)
            (result.Metadata ??= [])["gateway"] = ReportedProviderCost.Gateway(default, cost);
        if (result.Status == "failed") yield return writer.Failed(result);
        else yield return writer.Finished(result);
    }

    private static Dictionary<string, JsonElement> Prepare(ResponseRequest request)
    {
        WebTaskInput.RejectTools(request, "WebCrawlerAPI");
        var payload = Read(Id, request.AdditionalProperties, Reserved, legacyMetadata: true);
        var caps = payload.Where(p => p.Key.Equals("max_spend_usd", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (caps is not [{ Value: var cap }] || ReportedProviderCost.Amount(cap) is not (> 0 and var amount))
            throw new ProviderRequestException("WebCrawlerAPI requires a positive max_spend_usd.");
        Set(payload, "max_spend_usd", amount);

        var messages = (request.Input?.Items ?? []).OfType<ResponseInputMessage>().ToArray();
        var instructions = new[] { request.Instructions }.Concat(messages.Where(IsInstruction).Select(m => WebTaskInput.Text(m, "\n\n")));
        var system = string.Join("\n\n", instructions.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t!.Trim()));
        var turns = new List<string>();
        if (system.Length > 0) turns.Add($"instructions:\n{system}");
        if (request.Input?.Text is { } text && !string.IsNullOrWhiteSpace(text)) turns.Add($"user: {text.Trim()}");
        foreach (var message in messages.Where(m => !IsInstruction(m)))
            if (WebTaskInput.Text(message, "\n\n").Trim() is { Length: > 0 } content)
                turns.Add($"{message.Role.ToString().ToLowerInvariant()}: {content}");
        if (turns.Count != 0) Set(payload, "prompt", string.Join("\n\n", turns));
        else if (payload.GetValueOrDefault("prompt") is not { ValueKind: JsonValueKind.String } prompt || string.IsNullOrWhiteSpace(prompt.GetString()))
            throw new ProviderRequestException("WebCrawlerAPI requires a non-empty prompt.");

        var urls = WebTaskInput.FileUrls(messages.LastOrDefault(m => m.Role == ResponseRole.User)).ToArray();
        if (urls.Length > 0)
        {
            var seed = payload.GetValueOrDefault("urls");
            if (seed.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Array)) throw new ProviderRequestException("WebCrawlerAPI urls must be an array.");
            Set(payload, "urls", Array(seed).Concat(urls.Select(url => JsonSerializer.SerializeToElement(url))).ToArray());
        }
        if (request.Text is { } format && Property(Property(JsonSerializer.SerializeToElement(format, Json), "format"), "schema") is { ValueKind: JsonValueKind.Object } schema)
            Set(payload, "output_schema", schema);
        Set(payload, "model", request.Model);
        return payload;
    }

    private static bool IsInstruction(ResponseInputMessage message) => message.Role is ResponseRole.System or ResponseRole.Developer;
    private static string RunId(JsonElement run) => String(run, "id") is { Length: > 0 and <= 256 } id && id is not ("." or "..")
        ? id : throw new JsonException("WebCrawlerAPI did not return a valid job ID.");
    private static string Status(JsonElement run) => String(run, "status")?.ToLowerInvariant() ?? "queued";
    private static bool Terminal(string status) => status is "done" or "failed";

    private static Dictionary<string, JsonElement> RunMetadata(JsonElement run, string key)
    {
        var raw = SafeResult(run, key);
        var metadata = new Dictionary<string, JsonElement> { ["raw"] = raw };
        if (Property(raw, "data") is { ValueKind: JsonValueKind.Object or JsonValueKind.Array } data) metadata["structured_output"] = data;
        return metadata;
    }

    private static object[] Sources(JsonElement run, int length) => Array(Property(run, "urls"))
        .Where(value => value.ValueKind == JsonValueKind.String).Select(value => WebTaskInput.HttpUrl(value.GetString()))
        .OfType<string>().Distinct(StringComparer.Ordinal).Select(url => WebTaskInput.Citation(url, url, 0, length)).ToArray();
}
