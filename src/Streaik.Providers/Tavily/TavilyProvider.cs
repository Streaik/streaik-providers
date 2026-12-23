using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.Tavily;

public static class TavilyRegistration
{
    public static IServiceCollection AddTavily(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, TavilyProvider.Id, (_, client) =>
        {
            client.BaseAddress = new Uri("https://api.tavily.com/");
            client.Timeout = Timeout.InfiniteTimeSpan;
        });
        return services.AddProvider<TavilyProvider>(TavilyProvider.Id);
    }
}

internal sealed partial class TavilyProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "tavily";
    private static readonly (string Id, string Name)[] Models =
    [ ("auto", "Tavily Research Auto"), ("mini", "Tavily Research Mini"), ("pro", "Tavily Research Pro"),
      ("search", "Tavily Search"),
      ("map", "Tavily Map"),
      ("crawl", "Tavily Crawl"), ("extract", "Tavily Extract") ];
    private static readonly Dictionary<string, string> EmptyHeaders = [];
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase)
    { "model", "stream", "store", "background", "request_id", "previous_response_id", "conversation", "metadata", "messages", "tools", "tool_choice" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id))) yield break;
        foreach (var (id, name) in Models)
        {
            ct.ThrowIfCancellationRequested();
            yield return new() { Id = id, Name = name, OwnedBy = "Tavily", Type = "language", Tags = ["agent"] };
        }
        await Task.CompletedTask;
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var call = Prepare(request, false);
        using var limit = Deadline(ct);
        using var client = clients.CreateClient(Id);
        var report = await CompleteAsync(client, call, limit.Token);
        var writer = new AgentResponses(call.Model, Id, report.RequestId, CreatedAt(report.Raw));
        if (report.Error is { } error) return writer.Failed(report.Raw, error, Usage(report.Raw)).Response;
        writer.Add(writer.Message(report.Text, Citations(report.Sources, report.Text.Length)));
        return writer.Complete(report.Raw, Usage(report.Raw));
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var call = Prepare(request, true);
        using var limit = Deadline(ct);
        using var client = clients.CreateClient(Id);
        if (call.Path == "research")
        {
            await foreach (var item in StreamResearchAsync(client, call, limit.Token)) yield return item;
            yield break;
        }
        // Crawl and Extract only return a complete JSON document upstream.
        var report = await CompleteAsync(client, call, limit.Token);
        var writer = new AgentResponses(call.Model, Id, report.RequestId, CreatedAt(report.Raw));
        yield return writer.Created();
        foreach (var item in writer.Text(report.Text, Citations(report.Sources, report.Text.Length))) yield return item;
        yield return writer.Finished(report.Raw, Usage(report.Raw));
    }

    private Call Prepare(ResponseRequest request, bool streaming)
    {
        var model = request.Model?.ToLowerInvariant();
        if (model is not ("auto" or "mini" or "pro" or "search" or "map" or "crawl" or "extract"))
            throw new ProviderRequestException("Select a Tavily Research, Search, Map, Crawl, or Extract model.", 422);
        WebTaskInput.RejectTools(request, "Tavily");
        var key = RequiredKey(credentials, Id);
        var options = Read(Id, request.AdditionalProperties, Controls, legacyMetadata: true);
        var user = request.Input?.Items?.OfType<ResponseInputMessage>().LastOrDefault(message => message.Role == ResponseRole.User);
        if (model is "map")
        {
            var urls = Urls(Take(options, "url")).Concat(Urls(Take(options, "urls")))
                .Concat(WebTaskInput.FileUrls(user)).Distinct(StringComparer.Ordinal).ToArray();
            if (urls.Length != 1)
                throw new ProviderRequestException("Tavily Map requires exactly one HTTP(S) URL.", 422);
            Set(options, "url", urls[0]);
            var prompt = request.Input?.Text ?? WebTaskInput.Text(user);
            if (!Has(options, "instructions") && !string.IsNullOrWhiteSpace(prompt)) Set(options, "instructions", prompt);
            return new(model, model, key, options, null);
        }

        if (model is "crawl" or "extract")
        {
            var urls = Urls(Take(options, "url")).Concat(Urls(Take(options, "urls")))
                .Concat(WebTaskInput.FileUrls(user)).Distinct(StringComparer.Ordinal).ToArray();
            if (model == "crawl" && urls.Length != 1)
                throw new ProviderRequestException("Tavily Crawl requires exactly one HTTP(S) URL.", 422);
            if (model == "extract" && urls.Length is < 1 or > 20)
                throw new ProviderRequestException("Tavily Extract requires 1–20 HTTP(S) URLs.", 422);
            if (model == "crawl") Set(options, "url", urls[0]);
            else Set(options, "urls", urls);
            var field = model == "crawl" ? "instructions" : "query";
            var prompt = request.Input?.Text ?? WebTaskInput.Text(user);
            if (!Has(options, field) && !string.IsNullOrWhiteSpace(prompt)) Set(options, field, prompt);
            return new(model, model, key, options, null);
        }

        if (model is "search")
        {
            var query = Take(options, "query");
            if (query.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
                query = JsonSerializer.SerializeToElement(request.Input?.Text ?? WebTaskInput.Text(user) ?? request.Instructions ?? "");
            if (query.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(query.GetString()))
                throw new ProviderRequestException("Tavily Search requires non-empty text input.", 422);
            Set(options, "query", query);
            return new(model, model, key, options, null);
        }

        var includeUsage = Take(options, "include_usage");
        if (includeUsage.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.True or JsonValueKind.False))
            throw new ProviderRequestException("Tavily include_usage must be a boolean.", 422);
        var input = Take(options, "input");
        if (input.ValueKind == JsonValueKind.Undefined) input = JsonSerializer.SerializeToElement(ResearchPrompt(request));
        if (input.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(input.GetString()))
            throw new ProviderRequestException("Tavily Research requires non-empty text input.", 422);
        Set(options, "input", input);
        Set(options, "model", model);
        Set(options, "stream", streaming);
        if (!Has(options, "output_schema") && request.Text is { } text
            && Property(Property(JsonSerializer.SerializeToElement(text, ResponseJson.Default), "format"), "schema") is { ValueKind: JsonValueKind.Object } schema)
            Set(options, "output_schema", schema);
        return new(model, "research", key, options, includeUsage.ValueKind == JsonValueKind.Undefined ? null : includeUsage.GetBoolean());
    }

    private async Task<Report> CompleteAsync(HttpClient client, Call call, CancellationToken ct)
    {
        var raw = await PostAsync<Dictionary<string, JsonElement>, JsonElement>(client, call.Path, call.Options,
            Bearer(call.Key), EmptyHeaders, Json, ct);
        var id = String(raw, "request_id");
        if (call.Path != "research")
        {
            var safe = SafeResult(raw, call.Key);
            var (text, sources) = call.Path switch
            {
                "map" => MapOutput(safe),
                "search" => SearchOutput(safe),
                _ => CrawlExtractOutput(safe, call.Key)
            };
            return new(safe, String(safe, "request_id"), AgentWireMetadata.VisibleText(text, call.Key, final: true), sources);
        }

        if (!NativeVideoMedia.ValidId(id)) throw new JsonException("Tavily did not return a valid research request ID.");
        var path = $"research/{Uri.EscapeDataString(id!)}" + (call.IncludeUsage switch { true => "?include_usage=true", false => "?include_usage=false", _ => "" });
        var first = true;
        while (true)
        {
            var safe = SafeResult(raw, call.Key);
            var requestId = String(safe, "request_id") ?? AgentWireMetadata.VisibleText(id!, call.Key, final: true);
            switch (String(raw, "status"))
            {
                case "completed":
                    return new(safe, requestId, Content(Property(safe, "content")), Array(Property(safe, "sources")).ToArray());
                case "failed":
                    return new(safe, requestId, "", [], Error(safe));
                case null when first:
                case "pending":
                case "in_progress":
                    break;
                default:
                    throw new JsonException("Tavily returned an unknown research status.");
            }
            if (!first) await Task.Delay(TimeSpan.FromMilliseconds(800), ct);
            first = false;
            raw = await GetAsync<JsonElement>(client, path, Bearer(call.Key), ct);
        }
    }

    private static string ResearchPrompt(ResponseRequest request)
    {
        var sections = new List<string>();
        if (!string.IsNullOrWhiteSpace(request.Instructions)) sections.Add($"system: {request.Instructions}");
        if (request.Input?.Text is { } text) sections.Add(text);
        else foreach (var item in (request.Input?.Items ?? []).OfType<ResponseInputMessage>())
        {
            var turn = string.Join('\n', new[] { WebTaskInput.Text(item) }.Concat(WebTaskInput.FileUrls(item))
                .Where(value => !string.IsNullOrWhiteSpace(value)));
            if (turn.Length > 0) sections.Add($"{item.Role.ToString().ToLowerInvariant()}: {turn}");
        }
        return string.Join("\n\n", sections);
    }

    private static IEnumerable<string> Urls(JsonElement value)
    {
        if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) yield break;
        foreach (var item in value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToArray() : [value])
            yield return WebTaskInput.HttpUrl(item.ValueKind == JsonValueKind.String ? item.GetString() : null)
                ?? throw new ProviderRequestException("Tavily URLs must be HTTP(S) URLs without credentials.", 422);
    }

    private static JsonElement Take(Dictionary<string, JsonElement> options, string field)
    {
        var result = default(JsonElement);
        foreach (var alias in options.Keys.Where(name => name.Equals(field, StringComparison.OrdinalIgnoreCase)).ToArray())
            options.Remove(alias, out result);
        return result;
    }

    private static bool Has(Dictionary<string, JsonElement> options, string field)
        => options.Keys.Contains(field, StringComparer.OrdinalIgnoreCase);

    private static string Content(JsonElement item) => item.ValueKind switch
    { JsonValueKind.String => item.GetString()!, JsonValueKind.Null or JsonValueKind.Undefined => "", _ => item.GetRawText() };

    private static long? CreatedAt(JsonElement raw) => DateTimeOffset.TryParse(String(raw, "created_at"), out var value)
        ? value.ToUnixTimeSeconds() : Property(raw, "created") is { ValueKind: JsonValueKind.Number } number && number.TryGetInt64(out var created) ? created : null;

    private static ResponseUsage? Usage(JsonElement raw) => Property(raw, "usage") is { ValueKind: JsonValueKind.Object } value
        ? value.Deserialize<ResponseUsage>(ResponseJson.Default) : null;

    private static object[] Citations(IEnumerable<JsonElement> sources, int end) => sources
        .Select(source => (Url: SourceUrl(source), Source: source))
        .Where(source => source.Url is not null).DistinctBy(source => source.Url, StringComparer.Ordinal)
        .Select(source => (object)new { type = "url_citation", url = source.Url, title = String(source.Source, "title") ?? source.Url,
            start_index = 0, end_index = end, raw = source.Source }).ToArray();

    private static string Error(JsonElement raw) => String(Property(raw, "error"), "message") ?? String(raw, "error")
        ?? String(raw, "message") ?? "Tavily research failed.";

    private static CancellationTokenSource Deadline(CancellationToken ct)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(ct);
        source.CancelAfter(TimeSpan.FromMinutes(10));
        return source;
    }

    private static (string Text, JsonElement[] Sources) CrawlExtractOutput(JsonElement safe, string key)
    {
        var pages = Array(Property(safe, "results")).ToArray();
        var sections = pages.Select(page => $"## {String(page, "url")}\n\n{String(page, "raw_content")}")
            .Concat(Array(Property(safe, "failed_results")).Select(failure =>
                $"## Extraction failed: {String(failure, "url")}\n\n{String(failure, "error") ?? SafeResult(failure, key).GetRawText()}"));
        return (string.Join("\n\n", sections), pages);
    }

    private static (string Text, JsonElement[] Sources) SearchOutput(JsonElement safe)
    {
        var results = Array(Property(safe, "results")).ToArray();
        var sections = new List<string>();
        if (String(safe, "answer") is { Length: > 0 } answer) sections.Add(answer);
        sections.AddRange(results.Select(result =>
        {
            var url = String(result, "url");
            var title = String(result, "title") ?? url;
            var content = String(result, "content") ?? String(result, "raw_content");
            var text = string.IsNullOrWhiteSpace(content) ? "" : "\n\n" + content;
            return $"## [{title}]({url}){text}";
        }));
        return (string.Join("\n\n", sections), results);
    }

    private static (string Text, JsonElement[] Sources) MapOutput(JsonElement safe)
    {
        var urls = Array(Property(safe, "results")).Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString())
            .Where(item => !string.IsNullOrWhiteSpace(item)).ToArray();
        var heading = String(safe, "base_url");
        var body = urls.Length > 0 ? string.Join('\n', urls.Select(url => $"- {url}")) : "(no URLs found)";
        return ($"## {heading}\n\n{body}", Array(Property(safe, "results")).ToArray());
    }

    private static string? SourceUrl(JsonElement source) => source.ValueKind switch
    {
        JsonValueKind.String => WebTaskInput.HttpUrl(source.GetString()),
        JsonValueKind.Object => WebTaskInput.HttpUrl(String(source, "url")),
        _ => null
    };

    private sealed record Call(string Model, string Path, string Key, Dictionary<string, JsonElement> Options, bool? IncludeUsage);
    private sealed record Report(JsonElement Raw, string? RequestId, string Text, JsonElement[] Sources, string? Error = null);
}
