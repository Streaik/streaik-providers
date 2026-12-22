using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.ChatCompletions.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.GreenPT;

internal sealed partial class GreenPTProvider
{
    private static readonly HashSet<string> TaskFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "messages", "stream", "query", "url", "file", "files" };

    private static bool IsTextTask(string model) => model is OcrModel or SearchModel or ScrapeModel;

    public override Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => IsTextTask(request.Model) ? RunTaskAsync(request, headers, ct) : base.CompleteChatAsync(request, headers, ct);

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (IsTextTask(request.Model)) yield return NativeTextTask.Completed(await RunTaskAsync(request, headers, ct));
        else await foreach (var part in base.StreamChatAsync(request, headers, ct)) yield return part;
    }

    private async Task<ChatCompletion> RunTaskAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        NativeTextTask.Validate(request);
        var user = request.Messages.LastOrDefault(x => x.Role == "user") ?? throw new ProviderRequestException("GreenPT requires user input.");
        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, TaskFields, legacyMetadata: true);
        var key = ApiKey();
        using var client = CreateClient();
        if (request.Model == OcrModel)
        {
            using var form = new MultipartFormDataContent();
            var remaining = 20 * 1024 * 1024;
            var files = (user.Content.Parts ?? []).Where(x => x is ChatMessageFilePart or ChatMessageImagePart).ToArray();
            if (files.Length == 0) throw new ProviderRequestException("GreenPT OCR requires inline documents in the latest user message.", 422);
            foreach (var part in files)
            {
                var (data, name) = part switch
                {
                    ChatMessageFilePart { File: { FileId: null, FileData: { } source } file } => (source, file.Filename),
                    ChatMessageImagePart { ImageUrl.Url: { } source } => (source, null),
                    _ => throw new ProviderRequestException("GreenPT OCR requires inline files, not file IDs.", 422)
                };
                if (WebTaskInput.HttpUrl(data) is not null) throw new ProviderRequestException("GreenPT OCR does not accept remote documents.", 422);
                if (data.Length > remaining * 4L / 3 + 256) throw new ProviderRequestException("GreenPT OCR attachments exceed the upload limit.", 413);
                var input = data.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? EmbeddedAttachment.FromDataUrl(data, name)
                    : EmbeddedAttachment.FromBase64(data, null, name);
                if ((remaining -= input.Bytes.Length) < 0) throw new ProviderRequestException("GreenPT OCR attachments exceed the upload limit.", 413);
                var content = new ByteArrayContent(input.Bytes);
                content.Headers.ContentType = new(input.MediaType);
                form.Add(content, "files", input.Filename);
            }
            if (!options.ContainsKey("to_formats")) NativeMediaOptions.Set(options, "to_formats", "md");
            if (!options.ContainsKey("do_ocr")) NativeMediaOptions.Set(options, "do_ocr", true);
            foreach (var (name, value) in options)
            {
                if (name.Length == 0 || name.Any(char.IsControl)) throw new ProviderRequestException("Invalid GreenPT multipart option name.");
                if (value.ValueKind == JsonValueKind.Array)
                    foreach (var item in value.EnumerateArray()) form.Add(new StringContent(WireValue(item)), name);
                else form.Add(new StringContent(WireValue(value)), name);
            }
            var raw = await JsonAsync<JsonElement>(client, HttpMethod.Post, "tools/documents/convert/file", form, "Bearer", key, headers, ct);
            var documents = Property(raw, "documents");
            var text = (documents.ValueKind == JsonValueKind.Array ? Array(documents) : [raw])
                .Select(x => String(Property(x, "document"), "md_content") ?? String(x, "md_content")).OfType<string>().ToArray();
            if (text.Length == 0) throw new JsonException("GreenPT OCR did not return Markdown.");
            return NativeTextTask.Result(request.Model, Id, string.Join("\n\n", text), NativeMediaOptions.SafeResult(raw, key));
        }

        if (request.Model == SearchModel)
        {
            var inputText = NativeTextTask.Text(user.Content);
            if (string.IsNullOrWhiteSpace(inputText)) throw new ProviderRequestException("GreenPT web search requires a query.");
            NativeMediaOptions.Set(options, "query", inputText);
            var raw = await NativeHttp.PostAsync<Dictionary<string, JsonElement>, JsonElement>(client, "tools/websearch", options, Bearer(key), headers, Json, ct);
            raw = NativeMediaOptions.SafeResult(raw, key);
            var text = new System.Text.StringBuilder(String(raw, "note"));
            var citations = new List<ChatCompletionAnnotation>();
            foreach (var hit in Array(Property(raw, "results")))
            {
                var title = String(hit, "title");
                var url = WebTaskInput.HttpUrl(String(hit, "link"));
                var section = string.Join('\n', new[] { title, url, String(hit, "relevant_content") ?? String(hit, "snippet") }
                    .Where(s => !string.IsNullOrWhiteSpace(s)));
                if (section.Length == 0) continue;
                if (text.Length != 0) text.Append("\n\n");
                var start = text.Length;
                text.Append(section);
                if (url is not null) citations.Add(new() { UrlCitation = new() { Url = url, Title = title ?? url, StartIndex = start, EndIndex = text.Length } });
            }
            var completion = NativeTextTask.Result(request.Model, Id, text.ToString(), raw);
            if (citations.Count != 0) completion.Choices.Single().Message.Annotations = citations;
            return completion;
        }

        var scrapeText = user.Content.Text ?? string.Join('\n', (user.Content.Parts ?? []).OfType<ChatMessageTextPart>().Select(x => x.Text));
        var attachments = (user.Content.Parts ?? []).Select(x => x switch
        {
            ChatMessageFilePart { File.FileId: null } file => file.File.FileData,
            ChatMessageImagePart image => image.ImageUrl?.Url,
            _ => null
        });
        var urls = attachments.Concat(scrapeText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim('<', '>', '(', ')', '[', ']', ',', '.', '\'', '"')))
            .Select(value => WebTaskInput.HttpUrl(value)).OfType<string>().Distinct().Take(21).ToArray();
        if (urls.Length is 0 or > 20) throw new ProviderRequestException("GreenPT scraper requires 1 to 20 HTTP(S) URLs.");
        options.TryAdd("formats", JsonSerializer.SerializeToElement(new[] { "markdown" }));
        var pages = new List<string>();
        var responses = new List<JsonElement>();
        foreach (var url in urls)
        {
            NativeMediaOptions.Set(options, "url", url);
            var raw = await NativeHttp.PostAsync<Dictionary<string, JsonElement>, JsonElement>(client, "tools/crawl/scrape", options, Bearer(key), headers, Json, ct);
            if (Property(raw, "success").ValueKind == JsonValueKind.False || String(Property(raw, "data"), "markdown") is not { } markdown)
                throw new JsonException("GreenPT scraper did not return Markdown.");
            pages.Add(markdown);
            responses.Add(NativeMediaOptions.SafeResult(raw, key, url));
        }
        return NativeTextTask.Result(request.Model, Id, string.Join("\n\n", pages), new { responses });
    }

    private static string WireValue(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();
}
