using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.Responses;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.Exa;

internal sealed partial class ExaProvider
{
    private sealed class SearchResult
    {
        private readonly Dictionary<string, JsonElement> results = new(StringComparer.Ordinal);
        private readonly Dictionary<string, JsonElement> citations = new(StringComparer.Ordinal);
        private readonly List<object> frames = [];
        private int frameSize;
        private bool framesTruncated;
        private JsonElement cost, usage, output;
        public JsonElement Raw { get; private set; }

        public void Add(JsonElement raw)
        {
            Raw = raw;
            Collect(results, Array(Property(raw, "results")));
            Collect(citations, Array(Property(raw, "citations")));
            Collect(citations, Array(Property(Property(raw, "output"), "citations")));
            if (Property(raw, "costDollars") is { ValueKind: JsonValueKind.Object } dollars) cost = dollars;
            if (Property(raw, "usage") is { ValueKind: JsonValueKind.Object } native) usage = native;
            if (Property(Property(raw, "output"), "content") is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } content) output = content;
        }

        public void AddFrame(JsonElement raw, string? name, int size)
        {
            Add(raw);
            if (frames.Count < 256 && frameSize + size <= 2_000_000)
            {
                frames.Add(new { @event = name, data = raw });
                frameSize += size;
            }
            else framesTruncated = true;
        }

        public string Output(bool answer) => answer ? TextValue(Property(Raw, "answer")) ?? ""
            : TextValue(output) is { Length: > 0 } value ? value
            : string.Join("\n\n", results.Values.Select(item =>
            {
                var url = String(item, "url");
                var title = String(item, "title") ?? url;
                var highlights = string.Join("\n\n", Array(Property(item, "highlights")).Where(h => h.ValueKind == JsonValueKind.String).Select(h => h.GetString()));
                var body = highlights.Length == 0 ? String(item, "summary") ?? String(item, "text") : highlights;
                return $"[{title}]({url})\n{body}".TrimEnd();
            }));

        public object[] Annotations(int length) => ExaProvider.Annotations(citations.Values.Concat(results.Values), length);
        public object Metadata(string model) => new
        {
            backend = model == "answer" ? "answer" : "search", raw = Raw, results = results.Values, citations = citations.Values,
            usage = Optional(usage), costDollars = Optional(cost), frames = frames.Count == 0 ? null : frames, frames_truncated = framesTruncated
        };

        public ResponseUsage? Usage() => ExaProvider.Usage(usage);
        public ResponseResult WithCost(ResponseResult response) => AttachCost(response, cost);

        private static void Collect(Dictionary<string, JsonElement> items, IEnumerable<JsonElement> incoming)
        {
            foreach (var item in incoming)
                if (SourceUrl(item) is { } url && (items.Count < 256 || items.ContainsKey(url))) items[url] = item;
        }
    }

    private static string? SourceUrl(JsonElement item) => item.ValueKind == JsonValueKind.String ? item.GetString() : String(item, "url");

    private static object[] Annotations(IEnumerable<JsonElement> sources, int length)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<object>();
        foreach (var source in sources)
        {
            var url = SourceUrl(source);
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") || uri.UserInfo.Length != 0 || !seen.Add(url!)) continue;
            result.Add(new { type = "url_citation", url, title = String(source, "title") ?? url, start_index = 0, end_index = length, raw = source });
        }
        return [.. result];
    }

    private static ResponseUsage? Usage(JsonElement usage)
        => usage.ValueKind == JsonValueKind.Object ? usage.Deserialize<ResponseUsage>(ResponseJson.Default) : null;

    private static ResponseResult AttachCost(ResponseResult response, JsonElement cost)
    {
        if (ReportedProviderCost.Amount(Property(cost, "total")) is { } amount)
            (response.Metadata ??= [])["gateway"] = ReportedProviderCost.Gateway(default, amount);
        return response;
    }

    private static JsonElement? Optional(JsonElement value) => value.ValueKind == JsonValueKind.Undefined ? null : value;

    // Search result thumbnails are delivered only to the chat UI, with a separate credential-free client.
    internal static async IAsyncEnumerable<(string Url, string Mime, string? Name, JsonElement Raw)> ResultImagesAsync(
        ResponseResult response, IHttpClientFactory factory, [EnumeratorCancellation] CancellationToken ct)
    {
        var metadata = Property(response.AdditionalProperties?.GetValueOrDefault("providerMetadata") ?? default, Id);
        var images = Array(Property(metadata, "results")).Select(item => (Url: String(item, "image"), Raw: item))
            .Where(image => !string.IsNullOrWhiteSpace(image.Url)).DistinctBy(image => image.Url, StringComparer.Ordinal).Take(16);
        using var client = factory.CreateClient(Assets);
        var remaining = 16 * 1024 * 1024;
        foreach (var image in images)
        {
            if (remaining <= 0) yield break;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            string data, mime;
            Uri uri;
            try
            {
                uri = PublicMediaDelivery.RequirePublicHttpsUri(image.Url);
                (data, mime) = await PublicMediaDelivery.DownloadAsync(client, uri.AbsoluteUri, "image/png", Math.Min(remaining, 4 * 1024 * 1024), deadline.Token);
            }
            catch (Exception error) when (error is HttpRequestException or IOException or ProviderRequestException
                || error is OperationCanceledException && !ct.IsCancellationRequested) { continue; }
            remaining -= data.Length / 4 * 3;
            yield return ($"data:{mime};base64,{data}", mime, Path.GetFileName(uri.AbsolutePath), image.Raw);
        }
    }
}
