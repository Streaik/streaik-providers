using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.ChatCompletions.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class UpstageProvider
{
    private const string DocumentParseModel = "document-parse";
    private const int InlineDocumentLimit = 25 * 1024 * 1024;

    internal static bool IsDocumentParseModel(string? model) => model == DocumentParseModel;

    private async Task<ChatCompletion> CompleteDocumentChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var content = request.Messages.LastOrDefault(message => message.Role == "user")?.Content.Parts ?? [];
        var attachments = content.Select(part => part switch
        {
            ChatMessageFilePart file => new DocumentInput(file.File?.FileData, file.File?.Filename, file.File?.FileId, true),
            ChatMessageImagePart image => new DocumentInput(image.ImageUrl?.Url, null, null, false),
            _ => null
        }).OfType<DocumentInput>();
        var result = await ParseDocumentsAsync(attachments, request.Tools?.Any() == true, request.AdditionalProperties, headers, ct);
        return new()
        {
            Id = $"chatcmpl_{Guid.NewGuid():N}", Model = DocumentParseModel, Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Choices = [new() { Index = 0, FinishReason = "stop", Message = new() { Role = "assistant", Content = result.Markdown } }],
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(result.Metadata, Json) }
        };
    }

    private async IAsyncEnumerable<ChatCompletionUpdate> StreamDocumentChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await CompleteDocumentChatAsync(request, headers, ct);
        yield return new()
        {
            Id = result.Id, Model = result.Model, Created = result.Created, AdditionalProperties = result.AdditionalProperties,
            Choices = [new() { Index = 0, FinishReason = "stop", Delta = new() { Role = "assistant", Content = result.Choices.Single().Message.Content } }]
        };
    }

    private async Task<ResponseResult> CreateDocumentResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var content = request.Input?.Items?.OfType<ResponseInputMessage>().LastOrDefault(message => message.Role == ResponseRole.User)?.Content.Parts ?? [];
        var attachments = content.Select(part => part switch
        {
            InputFilePart file => new DocumentInput(file.FileData, file.Filename, file.FileId, true),
            InputImagePart image => new DocumentInput(image.ImageUrl, null, image.FileId, false),
            _ => null
        }).OfType<DocumentInput>();
        var result = await ParseDocumentsAsync(attachments, request.Tools?.Any() == true, request.AdditionalProperties, headers, ct);
        var id = $"resp_{Guid.NewGuid():N}";
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var output = JsonSerializer.SerializeToElement(new
        {
            type = "message", id = $"msg_{id}", role = "assistant", status = "completed",
            content = new[] { new { type = "output_text", text = result.Markdown, annotations = System.Array.Empty<object>() } }
        }, ResponseJson.Default);
        return new()
        {
            Id = id, Model = DocumentParseModel, CreatedAt = created, CompletedAt = created, Status = "completed", Output = [output],
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(result.Metadata, Json) }
        };
    }

    private async Task<DocumentResult> ParseDocumentsAsync(IEnumerable<DocumentInput> inputs, bool tools, Dictionary<string, JsonElement>? options,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (tools) throw new ProviderRequestException("Upstage Document Parse does not support chat tools.", 422);
        // Validate every attachment before making potentially billable calls.
        var files = new List<EmbeddedAttachment>();
        var remaining = InlineDocumentLimit;
        foreach (var input in inputs)
        {
            ct.ThrowIfCancellationRequested();
            var file = input.Decode(remaining);
            remaining -= file.Bytes.Length;
            files.Add(file);
        }
        if (files.Count == 0) throw new ProviderRequestException("Attach an inline document or image to the latest user message for Upstage Document Parse.", 422);

        var fields = new Dictionary<string, string> { ["ocr"] = "force" };
        foreach (var name in new[] { "mode", "ocr", "chart_recognition", "merge_multipage_tables", "exclude_categories", "dpi" })
        {
            var value = options?.GetValueOrDefault(name) ?? default;
            if (value.ValueKind is (JsonValueKind.Undefined or JsonValueKind.Null) && options?.GetValueOrDefault(Id) is { } scoped)
                value = Property(scoped, name);
            if (value.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                fields[name] = value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();
        }

        var markdown = new List<string>(files.Count);
        var documents = new List<object>(files.Count);
        using var client = CreateClient();
        var auth = Bearer(ApiKey());
        foreach (var file in files)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "v1/document-digitization");
            var form = file.Multipart(fieldName: "document");
            request.Content = form;
            form.Add(new StringContent(DocumentParseModel), "model");
            form.Add(new StringContent("[\"markdown\"]"), "output_formats");
            form.Add(new StringContent("false"), "coordinates");
            foreach (var (name, value) in fields) form.Add(new StringContent(value), name);
            auth(request.Headers);
            request.Headers.Accept.ParseAdd("application/json");
            NativeHttp.ApplyHeaders(request, headers);
            using var response = await NativeHttp.SendAsync(client, request, ct);
            var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
            markdown.Add(String(Property(body, "content"), "markdown") ?? throw new JsonException("Upstage Document Parse did not return Markdown."));
            documents.Add(new { filename = file.Filename, api = String(body, "api"), model = String(body, "model"),
                usage = body.TryGetProperty("usage", out var usage) ? (JsonElement?)usage : null, headers = NativeHttp.SafeResponseMetadataHeaders(response) });
        }
        return new(string.Join("\n\n", markdown), new() { [Id] = new { documents } });
    }

    private static IEnumerable<ResponseStreamPart> DocumentResponseEvents(ResponseResult result)
    {
        var item = (JsonElement)result.Output.Single();
        var itemId = String(item, "id");
        var part = item.GetProperty("content")[0];
        var text = String(part, "text");
        yield return Event(new { type = "response.created", sequence_number = 0,
            response = new { id = result.Id, @object = "response", created_at = result.CreatedAt, model = result.Model, status = "in_progress", output = System.Array.Empty<object>() } });
        yield return Event(new { type = "response.output_item.added", sequence_number = 1, output_index = 0,
            item = new { type = "message", id = itemId, role = "assistant", status = "in_progress", content = System.Array.Empty<object>() } });
        yield return Event(new { type = "response.content_part.added", sequence_number = 2, output_index = 0, item_id = itemId, content_index = 0,
            part = new { type = "output_text", text = "", annotations = System.Array.Empty<object>() } });
        yield return Event(new { type = "response.output_text.delta", sequence_number = 3, output_index = 0, item_id = itemId, content_index = 0, delta = text });
        yield return Event(new { type = "response.output_text.done", sequence_number = 4, output_index = 0, item_id = itemId, content_index = 0, text });
        yield return Event(new { type = "response.content_part.done", sequence_number = 5, output_index = 0, item_id = itemId, content_index = 0, part });
        yield return Event(new { type = "response.output_item.done", sequence_number = 6, output_index = 0, item });
        yield return Event(new { type = "response.completed", sequence_number = 7, response = result });

        static ResponseStreamPart Event<T>(T value) => JsonSerializer.SerializeToElement(value, ResponseJson.Default).Deserialize<ResponseStreamPart>(ResponseJson.Default)!;
    }

    private sealed record DocumentResult(string Markdown, Dictionary<string, object> Metadata);

    private sealed record DocumentInput(string? Data, string? Filename, string? FileId, bool AllowRawBase64)
    {
        public EmbeddedAttachment Decode(int remaining)
        {
            const string unsupported = "Upstage Document Parse requires inline base64 attachments; URLs and file IDs are not supported.";
            if (Data is not { Length: > 0 } data || FileId is not null) throw new ProviderRequestException(unsupported, 422);
            var dataUrl = data.StartsWith("data:", StringComparison.OrdinalIgnoreCase);
            if (!dataUrl && (!AllowRawBase64 || data.Contains("://", StringComparison.Ordinal))) throw new ProviderRequestException(unsupported, 422);
            if (data.Length > ((remaining + 2) / 3) * 4 + 256) throw TooLarge();
            var file = dataUrl ? EmbeddedAttachment.FromDataUrl(data, Filename) : EmbeddedAttachment.FromBase64(data, null, Filename);
            return file.Bytes.Length <= remaining ? file : throw TooLarge();
        }

        private static ProviderRequestException TooLarge() => new("Upstage Document Parse attachments exceed the inline size limit.", 413);
    }
}
