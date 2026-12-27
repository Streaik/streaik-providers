using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.ChatCompletions.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class IonosProvider
{
    private const int OcrImageBytes = 12 * 1024 * 1024, OcrRequestBytes = 16 * 1024 * 1024, OcrMaxPages = 100;

    public override Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => IsOcrModel(request.Model) ? ExtractOcrAsync(request, headers, ct) : base.CompleteChatAsync(request, headers, ct);

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (!IsOcrModel(request.Model))
        {
            await foreach (var update in base.StreamChatAsync(request, headers, ct)) yield return update;
            yield break;
        }

        var result = await ExtractOcrAsync(request, headers, ct);
        var completed = NativeTextTask.Completed(result);
        completed.Choices.Single().FinishReason = result.Choices.Single().FinishReason;
        yield return completed;
    }

    private async Task<ChatCompletion> ExtractOcrAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        NativeTextTask.Validate(request);
        if (request.Functions?.Any() == true || request.FunctionCall is not null || request.ToolChoice is not null
            || request.NumberOfChoices is > 1 || request.Messages.Any(message => message.ToolCalls?.Any() == true))
            throw new ProviderRequestException("IONOS OCR requires a single Markdown result without tool calls.", 422);

        var parts = NativeDocumentChat.LatestUser(request).Parts ?? [];
        if (parts.Any(part => part is not (ChatMessageFilePart or ChatMessageImagePart or ChatMessageTextPart)))
            throw new ProviderRequestException("IONOS OCR only accepts images and inline PDFs.", 422);
        var attachments = parts.Where(part => part is ChatMessageFilePart or ChatMessageImagePart).ToArray();
        if (attachments.Length == 0) throw new ProviderRequestException("IONOS OCR requires an image or inline PDF in the latest user message.", 422);
        if (attachments.Length > OcrMaxPages) throw new ProviderRequestException("The OCR page limit has been exceeded.", 413);

        // The model ignores prompts and always emits Markdown. Retain the native generation options.
        PrepareCompatibleRequest(request);
        var body = NativeOptionsPayload.Build(request, Id, Json, false);
        body.Remove("stream_options");
        body.Remove("tools");
        var pages = new List<(ChatCompletion Result, ChatCompletionChoice Choice, string Text)>();
        using var client = CreateClient();
        var auth = ChatAuth();
        for (var index = 0; index < attachments.Length; index++)
        {
            ct.ThrowIfCancellationRequested();
            var remaining = OcrMaxPages - pages.Count - (attachments.Length - index - 1);
            foreach (var url in OcrImages(attachments[index], index, remaining, ct))
            {
                var result = await ReadOcrPageAsync(client, body, url, auth, headers, ct);
                if (result.Choices.SingleOrDefault() is not { Message.Content: { } text } choice)
                    throw new JsonException("IONOS OCR returned no Markdown text.");
                pages.Add((result, choice, text));
            }
        }

        if (pages.Count == 1) return pages[0].Result;
        var combined = NativeTextTask.Result(request.Model, Id, string.Join("\n\n", pages.Select(page => page.Text)),
            new { pages = pages.Select(page => page.Result).ToArray() });
        combined.Choices.Single().FinishReason = pages.Select(page => page.Choice.FinishReason)
            .FirstOrDefault(reason => reason is not (null or "stop")) ?? "stop";
        var usage = pages.Select(page => page.Result.Usage).OfType<ChatCompletionUsage>().ToArray();
        if (usage.Length > 0) combined.Usage = new()
        {
            PromptTokens = usage.Sum(item => item.PromptTokens), CompletionTokens = usage.Sum(item => item.CompletionTokens),
            TotalTokens = usage.Sum(item => item.TotalTokens)
        };
        return combined;
    }

    private async Task<ChatCompletion> ReadOcrPageAsync(HttpClient client, Dictionary<string, JsonElement> body, string url,
        Action<HttpRequestHeaders> auth, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        body["messages"] = JsonSerializer.SerializeToElement(new[]
        {
            new { role = "user", content = new[] { new { type = "image_url", image_url = new { url } } } }
        }, Json);
        using var outbound = NativeHttp.Post(ChatEndpointPath, body, auth, headers, Json, "application/json");
        // Buffer the exact wire body once, including the JSON overhead and escaping, before sending it.
        try { await outbound.Content!.LoadIntoBufferAsync(OcrRequestBytes, ct); }
        catch (HttpRequestException) { throw new ProviderRequestException("IONOS OCR requests must not exceed 16 MiB.", 413); }
        using var response = await NativeHttp.SendAsync(client, outbound, ct);
        return await NativeHttp.ReadAsync<ChatCompletion>(response, Json, ct);
    }

    private static IEnumerable<string> OcrImages(ChatMessageContentPart part, int index, int pageLimit, CancellationToken ct)
    {
        // Limit the encoded input before the shared attachment reader allocates a decoded buffer.
        var value = part switch { ChatMessageImagePart image => image.ImageUrl?.Url, ChatMessageFilePart file => file.File?.FileData, _ => null };
        if (value?.Length > OcrRequestBytes + 256) throw new ProviderRequestException("IONOS OCR inline attachments must not exceed 12 MiB.", 413);
        var document = NativeDocumentChat.ReadFile(part, index, allowUrl: true, providerValidatesUrl: true);
        if (document.Url is { } url)
        {
            if (part is ChatMessageFilePart || new Uri(url).AbsolutePath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                throw new ProviderRequestException("IONOS OCR accepts public image URLs; upload PDFs as inline data.", 422);
            yield return url;
            yield break;
        }

        var data = document.Base64!;
        var size = data.Length / 4 * 3 - (data.EndsWith("==", StringComparison.Ordinal) ? 2 : data.EndsWith('=') ? 1 : 0);
        if (size > OcrImageBytes) throw new ProviderRequestException("IONOS OCR inline attachments must not exceed 12 MiB.", 413);
        if (string.Equals(document.MediaType, "application/pdf", StringComparison.OrdinalIgnoreCase)
            || document.Filename.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) || data.StartsWith("JVBERi0", StringComparison.Ordinal))
        {
            foreach (var page in PdfPageRasterizer.JpegPages(Convert.FromBase64String(data), pageLimit, ct))
            {
                if (page.Length > OcrImageBytes) throw new ProviderRequestException("A rendered IONOS OCR page exceeds 12 MiB.", 413);
                yield return $"data:image/jpeg;base64,{Convert.ToBase64String(page)}";
            }
        }
        else if (document.MediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true)
            yield return $"data:{document.MediaType};base64,{data}";
        else throw new ProviderRequestException("IONOS OCR only accepts images and inline PDFs.", 422);
    }
}
