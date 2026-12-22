using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.WebsearchAPI;

public static class WebsearchAPIRegistration
{
    public static IServiceCollection AddWebsearchAPI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, WebsearchAPIProvider.Id, "https://api.websearchapi.ai/");
        PublicMediaDelivery.AddClient(services, WebsearchAPIProvider.Assets);
        return services.AddProvider<WebsearchAPIProvider>(WebsearchAPIProvider.Id);
    }
}

internal sealed class WebsearchAPIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IResponsesProvider, IModelListingProvider, INativeChatOptionsProvider
{
    internal const string Id = "websearchapi", Assets = "websearchapi-assets";
    private const int ImageLimit = 8 * 1024 * 1024;
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase) { "model", "stream", "query", "url", "tools", "tool_choice" };

    public bool UsesScopedChatOptions => true;

    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct) => StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct);

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await foreach (var part in RunAsync(request, false, ct))
            if (part is ResponseCompleted { Response: { } response }) return response;
        throw new IOException("WebsearchAPI did not return a result.");
    }

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => RunAsync(request, true, ct);

    private async IAsyncEnumerable<ResponseStreamPart> RunAsync(ResponseRequest request, bool stream, [EnumeratorCancellation] CancellationToken ct)
    {
        var scrape = request.Model?.Trim().ToLowerInvariant() switch
        {
            "webscraper" => true, "websearch" => false, _ => throw new ProviderRequestException("Unsupported WebsearchAPI model.", 422)
        };
        WebTaskInput.RejectTools(request, "WebsearchAPI");
        var options = Read(Id, request.AdditionalProperties, Reserved, legacyMetadata: true);
        var latest = request.Input?.Items?.OfType<ResponseInputMessage>().LastOrDefault(m => m.Role == ResponseRole.User);
        var urls = WebTaskInput.FileUrls(latest).ToArray();
        var text = WebTaskInput.Text(latest);
        var query = !string.IsNullOrWhiteSpace(request.Input?.Text) ? request.Input.Text : !string.IsNullOrWhiteSpace(text) ? text : request.Instructions;
        if (scrape && urls.Length == 0) throw new ProviderRequestException("WebScraper requires an HTTPS URL attachment in the latest user message.");
        if (!scrape && string.IsNullOrWhiteSpace(query)) throw new ProviderRequestException("WebSearch requires non-empty text input.");

        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(150));
        var token = deadline.Token;
        var results = new List<Dictionary<string, object?>>();
        var files = new List<Screenshot>();
        var output = new StringBuilder();
        var citations = new List<object>();
        var remainingImageBytes = ImageLimit;
        if (scrape)
        {
            Default(options, "returnFormat", "markdown");
            var screenshot = options.First(p => p.Key.Equals("returnFormat", StringComparison.OrdinalIgnoreCase)).Value is
                { ValueKind: JsonValueKind.String } format && format.GetString() is "screenshot" or "pageshot";
            // Buffer the batch before emitting success and stop at the first failed URL.
            foreach (var url in urls)
            {
                Set(options, "url", url);
                var (raw, fields, file) = await SendAsync(client, "scrape", options, key, remainingImageBytes, token);
                fields["requestedUrl"] = url;
                var data = Property(raw, "data");
                if (file is null && data.ValueKind != JsonValueKind.Object) throw new JsonException("WebsearchAPI scrape response is missing its data object.");
                var source = WebTaskInput.HttpUrl(String(data, "url")) ?? url;
                var title = String(data, "title") ?? source;
                var start = output.Length;
                output.Append(Link(title, source)).Append("\n\n");
                var content = Property(data, "content");
                if (file is null && screenshot && content.ValueKind == JsonValueKind.String && content.GetString() is { } location
                    && (location.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) || WebTaskInput.HttpUrl(location) is not null))
                {
                    file = await ScreenshotAsync(location, remainingImageBytes, token);
                    raw = SafeMediaResult(raw, key, [location]);
                }
                else if (file is null && content.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                    output.Append(content.ValueKind == JsonValueKind.String ? content.GetString() : content.GetRawText()).Append("\n\n");
                AppendSummary(output, data, "links", "Links");
                AppendSummary(output, data, "images", "Images");
                citations.Add(WebTaskInput.Citation(source, title, start, output.Length));
                if (raw.ValueKind == JsonValueKind.Object) fields["raw"] = raw;
                if (file is not null)
                {
                    remainingImageBytes -= file.Bytes;
                    files.Add(file with { Raw = JsonSerializer.SerializeToElement(fields, Json) });
                }
                results.Add(fields);
            }
        }
        else
        {
            Default(options, "includeAnswer", true);
            Default(options, "includeContent", true);
            Default(options, "contentFormat", "markdown");
            Set(options, "query", query);
            var (raw, fields, _) = await SendAsync(client, "ai-search", options, key, 0, token);
            fields["raw"] = raw;
            results.Add(fields);
            if (String(raw, "answer") is { } answer && !string.IsNullOrWhiteSpace(answer)) output.Append(answer).Append("\n\n");
            foreach (var entry in Array(Property(raw, "organic")))
            {
                var url = WebTaskInput.HttpUrl(String(entry, "url"));
                var title = String(entry, "title") ?? url ?? "Result";
                var start = output.Length;
                output.Append(url is null ? title : Link(title, url));
                if (url is not null) citations.Add(new { type = "url_citation", url, title, start_index = start, end_index = output.Length, raw = entry });
                output.Append("\n\n");
                if ((String(entry, "content") ?? String(entry, "description")) is { } body) output.Append(body).Append("\n\n");
            }
        }

        var metadata = scrape ? new Dictionary<string, object?>() : new(results[0]);
        metadata["results"] = results;
        if (files.Count > 0) metadata["files"] = files.Select(file => new { url = $"data:{file.Mime};base64,{file.Base64}", media_type = file.Mime, raw = file.Raw });
        var writer = new AgentResponses(scrape ? "WebScraper" : "WebSearch", Id);
        var answerText = output.ToString();
        if (stream)
        {
            yield return writer.Created();
            if (answerText.Length > 0) foreach (var part in writer.Text(answerText, [.. citations])) yield return part;
        }
        else if (answerText.Length > 0) writer.Add(writer.Message(answerText, [.. citations]));
        yield return writer.Finished(metadata);
    }

    private static async Task<(JsonElement Raw, Dictionary<string, object?> Fields, Screenshot? File)> SendAsync(HttpClient client, string path,
        Dictionary<string, JsonElement> payload, string key, int remaining, CancellationToken ct)
    {
        using var outbound = NativeHttp.Post(path, payload, NativeHttp.Bearer(key), new Dictionary<string, string>(), Json, "application/json");
        using var response = await NativeHttp.SendAsync(client, outbound, ct);
        var fields = new Dictionary<string, object?>();
        foreach (var name in new[] { "X-Credits-Consumed", "X-Credits-Remaining" })
            if (response.Headers.TryGetValues(name, out var values)) fields[name] = string.Join(",", values);
        if (path == "scrape" && response.Content.Headers.ContentType?.MediaType is { } mime && mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
        {
            await using var body = await response.Content.ReadAsStreamAsync(ct);
            return (default, fields, MakeScreenshot(await BoundedBase64Async(body, remaining, ct), mime));
        }
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        if (raw.ValueKind != JsonValueKind.Object) throw new JsonException("WebsearchAPI expected a JSON object.");
        if (Property(raw, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.False)
            || Property(raw, "code") is { ValueKind: JsonValueKind.Number } code && code.TryGetInt32(out var status) && status >= 400)
            throw new HttpRequestException($"WebsearchAPI {path} reported a failure.");
        return (SafeResult(raw, key), fields, null);
    }

    private async Task<Screenshot> ScreenshotAsync(string location, int remaining, CancellationToken ct)
    {
        if (location.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = location.IndexOf(',');
            if (comma < 13 || !location.AsSpan(0, comma).EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
                throw new JsonException("Invalid WebsearchAPI screenshot data URL.");
            if (location.Length - comma - 1 > ((long)remaining + 2) / 3 * 4) throw new IOException("WebsearchAPI screenshots exceed the inline limit.");
            byte[] data;
            try { data = Convert.FromBase64String(location[(comma + 1)..]); }
            catch (FormatException ex) { throw new JsonException("Invalid WebsearchAPI screenshot data.", ex); }
            if (data.Length > remaining) throw new IOException("WebsearchAPI screenshots exceed the inline limit.");
            return MakeScreenshot(Convert.ToBase64String(data), new System.Net.Http.Headers.MediaTypeHeaderValue(location[5..(comma - 7)]).MediaType!);
        }
        using var assets = clients.CreateClient(Assets);
        var (base64, mime) = await PublicMediaDelivery.DownloadAsync(assets, location, "image/png", remaining, ct);
        return MakeScreenshot(base64, mime);
    }

    private static Screenshot MakeScreenshot(string base64, string mime) => base64.Length == 0
        ? throw new JsonException("WebsearchAPI returned an empty screenshot.")
        : new(base64, mime, base64.Length / 4 * 3 - (base64.EndsWith("==", StringComparison.Ordinal) ? 2 : base64.EndsWith('=') ? 1 : 0));

    private static void Default(Dictionary<string, JsonElement> options, string name, object value)
    {
        if (!options.Keys.Any(key => key.Equals(name, StringComparison.OrdinalIgnoreCase))) Set(options, name, value);
    }

    private static string Link(string title, string url) => $"[{title.Replace("\\", "\\\\").Replace("[", "\\[").Replace("]", "\\]").Replace('\r', ' ').Replace('\n', ' ')}](<{url.Replace("<", "%3C").Replace(">", "%3E")}>)";

    private static void AppendSummary(StringBuilder text, JsonElement data, string property, string heading)
    {
        if (Property(data, property) is not { ValueKind: JsonValueKind.Object } summary) return;
        text.Append("\n### ").Append(heading).Append('\n');
        foreach (var item in summary.EnumerateObject())
            if (WebTaskInput.HttpUrl(item.Name) is { } url)
                text.Append("- ").Append(Link(item.Value.ValueKind == JsonValueKind.String ? item.Value.GetString()! : url, url)).Append('\n');
    }

    private sealed record Screenshot(string Base64, string Mime, int Bytes, JsonElement Raw = default);
}
