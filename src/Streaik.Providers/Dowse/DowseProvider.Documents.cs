using System.Buffers.Text;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Streaik.Responses;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Dowse;

internal sealed partial class DowseProvider
{
    private const int FileLimit = 4 * 1024 * 1024;
    private static readonly HashSet<string> DocumentExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".docx", ".doc", ".xlsx", ".xlsm", ".xls", ".pptx", ".ppt", ".odt", ".ods", ".odp", ".epub", ".rtf", ".csv"
    };

    private static readonly Dictionary<string, string> DocumentMedia = new(StringComparer.OrdinalIgnoreCase)
    {
        ["application/pdf"] = ".pdf", ["application/msword"] = ".doc", ["application/vnd.ms-excel"] = ".xls",
        ["application/vnd.ms-powerpoint"] = ".ppt", ["application/vnd.ms-excel.sheet.macroenabled.12"] = ".xlsm",
        ["application/vnd.openxmlformats-officedocument.wordprocessingml.document"] = ".docx",
        ["application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"] = ".xlsx",
        ["application/vnd.openxmlformats-officedocument.presentationml.presentation"] = ".pptx",
        ["application/vnd.oasis.opendocument.text"] = ".odt", ["application/vnd.oasis.opendocument.spreadsheet"] = ".ods",
        ["application/vnd.oasis.opendocument.presentation"] = ".odp", ["application/epub+zip"] = ".epub",
        ["application/rtf"] = ".rtf", ["text/rtf"] = ".rtf", ["text/csv"] = ".csv"
    };

    private static string[] ExtractUrls(Turn input, Dictionary<string, JsonElement> body)
    {
        var urls = new List<string>(OptionUrls(body, 20));
        foreach (var part in input.Attachments)
        {
            if (part is not InputFilePart { FileId: null } file || HttpUrl(file.FileUrl ?? file.FileData) is not { } link)
                throw new ProviderRequestException("Dowse Extract takes HTTP(S) links. Use Dowse Parse for uploaded documents.", 422);
            urls.Add(link);
        }
        if (input.Text is { Length: > 0 } text)
        {
            foreach (Match match in Links().Matches(text))
            {
                var link = match.Value.TrimEnd('.', ',', ';', '!', '?', ']', '}');
                if (link.EndsWith(')'))
                {
                    var end = link.Length;
                    var excess = link.Count(ch => ch == ')') - link.Count(ch => ch == '(');
                    while (excess-- > 0 && end > 0 && link[end - 1] == ')') end--;
                    link = link[..end];
                }
                if (HttpUrl(link) is not { } valid)
                    throw new ProviderRequestException("Dowse requires HTTP(S) URLs without embedded credentials.", 422);
                urls.Add(valid);
            }
        }
        var distinct = urls.Distinct(StringComparer.Ordinal).ToArray();
        if (distinct.Length is < 1 or > 20)
            throw new ProviderRequestException("Dowse Extract requires 1 to 20 HTTP(S) links without embedded credentials.", 422);
        return distinct;
    }

    [GeneratedRegex("https?://[^\\s<>\"`]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Links();

    private static EmbeddedAttachment[] ParseFiles(Turn input)
    {
        if (input.Attachments.Length == 0)
            throw new ProviderRequestException("Attach a document to the latest user turn. Use Dowse Extract for linked documents.", 422);
        return input.Attachments.Select(part =>
        {
            if (part is not InputFilePart { FileId: null, FileUrl: null, FileData: { Length: > 0 } data } file || HttpUrl(data) is not null)
                throw new ProviderRequestException("Dowse Parse requires uploaded files, not links or file IDs. Use Dowse Extract for linked documents.", 422);
            var dataUrl = data.StartsWith("data:", StringComparison.OrdinalIgnoreCase);
            var comma = dataUrl ? data.IndexOf(',') : -1;
            var encoded = data.AsSpan(comma + 1);
            if (!Base64.IsValid(encoded, out var length) || length == 0)
                throw new ProviderRequestException("Dowse Parse requires a valid base64 document.", 422);
            if (length > FileLimit) throw new ProviderRequestException("Dowse Parse accepts documents up to 4 MB per file.", 413);
            var attachment = dataUrl ? EmbeddedAttachment.FromDataUrl(data, file.Filename)
                : EmbeddedAttachment.FromBase64(data, null, file.Filename);
            var extension = Path.GetExtension(attachment.Filename);
            if (!DocumentExtensions.Contains(extension) && extension is "" or ".bin" && DocumentMedia.TryGetValue(attachment.MediaType, out var inferred))
                attachment = attachment with { Filename = Path.GetFileNameWithoutExtension(attachment.Filename) + inferred };
            if (!DocumentExtensions.Contains(Path.GetExtension(attachment.Filename)))
                throw new ProviderRequestException("Dowse Parse requires a supported document filename (PDF, Office, OpenDocument, EPUB, RTF, or CSV).", 422);
            return attachment;
        }).ToArray();
    }

    private static async Task<Outcome> ParseAsync(HttpClient client, Dictionary<string, JsonElement> options,
        EmbeddedAttachment[] files, string key, CancellationToken ct)
    {
        string? format = null;
        string? maxChars = null;
        if (options.TryGetValue("format", out var requestedFormat))
        {
            if (requestedFormat.ValueKind != JsonValueKind.String || requestedFormat.GetString() is not ("markdown" or "text"))
                throw new ProviderRequestException("Dowse Parse format must be markdown or text.", 422);
            format = requestedFormat.GetString();
        }
        if (options.TryGetValue("max_chars", out var requestedChars))
        {
            if (requestedChars.ValueKind != JsonValueKind.Number || !requestedChars.TryGetInt32(out var count))
                throw new ProviderRequestException("Dowse Parse max_chars must be an integer.", 422);
            maxChars = count.ToString(CultureInfo.InvariantCulture);
        }

        var results = new List<JsonElement>();
        var failures = new List<object>();
        UpstreamHttpException? firstFailure = null;
        var texts = new List<string>();
        foreach (var file in files)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "parse") { Content = file.Multipart() };
            var form = (MultipartFormDataContent)request.Content;
            if (format is not null) form.Add(new StringContent(format), "format");
            if (maxChars is not null) form.Add(new StringContent(maxChars), "max_chars");
            NativeHttp.Bearer(key)(request.Headers);
            request.Headers.Accept.ParseAdd("application/json");
            try
            {
                using var response = await NativeHttp.SendAsync(client, request, ct, ErrorMessage);
                var raw = SafeObject(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key, []);
                texts.Add(String(raw, "content") ?? throw new JsonException("Dowse Parse did not return document content."));
                results.Add(raw);
            }
            catch (UpstreamHttpException error) when ((int?)error.StatusCode is 400 or 413 or 415 or 422)
            {
                firstFailure ??= error;
                failures.Add(new { filename = file.Filename, status = (int?)error.StatusCode, error = error.Diagnostic });
            }
        }
        if (results.Count == 0 && firstFailure is not null) throw firstFailure;

        var usages = results.Select(raw => Property(raw, "usage")).ToArray();
        JsonElement usage = default;
        if (usages.Length == 1) usage = usages[0];
        else if (usages.All(item => CreditCount(item, "credits") is not null))
        {
            var totals = new Dictionary<string, long> { ["credits"] = usages.Sum(item => CreditCount(item, "credits")!.Value) };
            if (CreditCount(usages[^1], "remaining_credits") is { } balance) totals["remaining_credits"] = balance;
            usage = JsonSerializer.SerializeToElement(totals, Json);
        }
        return new(string.Join("\n\n", texts), [], new { results, failed_results = failures, usage = Optional(usage) }, usage);
    }
}
