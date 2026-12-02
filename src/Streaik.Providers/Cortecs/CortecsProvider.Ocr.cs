using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class CortecsProvider
{
    private static readonly HashSet<string> OcrControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "document", "input", "messages", "tools", "stream", "store" };

    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsOcrModel(request.Model)) return await base.CompleteChatAsync(request, headers, ct);
        var result = await ReadOcrAsync(request.Model, request, Json, "messages", headers, ct);
        return new() { Id = result.Id, Created = result.Created, Model = result.Model,
            Choices = [new ChatCompletionChoice { FinishReason = "stop", Message = new ChatCompletionResponseMessage { Content = result.Text } }],
            MetadataExtensions = result.Metadata };
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (!IsOcrModel(request.Model))
        {
            await foreach (var part in base.StreamChatAsync(request, headers, ct)) yield return part;
            yield break;
        }
        var result = await ReadOcrAsync(request.Model, request, Json, "messages", headers, ct);
        yield return new() { Id = result.Id, Created = result.Created, Model = result.Model,
            Choices = [new ChatCompletionStreamChoice { Delta = new ChatCompletionDelta { Role = "assistant", Content = result.Text } }] };
        yield return new() { Id = result.Id, Created = result.Created, Model = result.Model,
            Choices = [new ChatCompletionStreamChoice { Delta = new ChatCompletionDelta(), FinishReason = "stop" }],
            AdditionalProperties = new() { ["metadata"] = JsonSerializer.SerializeToElement(result.Metadata) } };
    }

    private async Task<MessagesResponse> CreateOcrMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => OcrMessage(await ReadOcrAsync(request.Model!, request, MessagesJson.Default, "messages", headers, ct));

    private async IAsyncEnumerable<MessageStreamPart> StreamOcrMessageAsync(MessagesRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await ReadOcrAsync(request.Model!, request, MessagesJson.Default, "messages", headers, ct);
        var message = OcrMessage(result);
        message.Content = [];
        message.Metadata = null;
        message.StopReason = null;
        yield return new() { Type = "message_start", Message = message };
        yield return OcrEvent<MessageStreamPart>(new { type = "content_block_start", index = 0, content_block = new { type = "text", text = "" } }, MessagesJson.Default);
        yield return OcrEvent<MessageStreamPart>(new { type = "content_block_delta", index = 0, delta = new { type = "text_delta", text = result.Text } }, MessagesJson.Default);
        yield return new() { Type = "content_block_stop", Index = 0 };
        yield return OcrEvent<MessageStreamPart>(new { type = "message_delta", delta = new { stop_reason = "end_turn" }, usage = new { output_tokens = 0 } }, MessagesJson.Default);
        yield return new() { Type = "message_stop", Metadata = result.Metadata };
    }

    private async Task<OcrResult> ReadOcrAsync<T>(string model, T request, JsonSerializerOptions json, string history,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var source = JsonSerializer.SerializeToElement(request, json);
        if (Property(source, "tools") is { ValueKind: JsonValueKind.Array } tools && tools.GetArrayLength() != 0)
            throw new ProviderRequestException("Cortecs OCR does not run chat tools.", 422);
        var user = Array(Property(source, history)).LastOrDefault(item => String(item, "role") == "user");
        var parts = Array(Property(user, "content")).ToArray();
        var documents = parts.Select(Document).OfType<OcrDocument>().ToArray();
        if (documents.Length == 0) throw new ProviderRequestException("Cortecs OCR requires a document or image in the latest user message.");

        // Native routes carry scoped options, whereas the Vercel Responses bridge already
        // flattens unknown provider fields. Neither should forward the text envelope to OCR.
        var contractFields = json.GetTypeInfo(typeof(T)).Properties.Where(property => !property.IsExtensionData)
            .Select(property => property.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var extensions = source.EnumerateObject().Where(property => !contractFields.Contains(property.Name))
            .ToDictionary(property => property.Name, property => property.Value);
        var body = NativeMediaOptions.Read(Id, extensions, OcrControls);
        var requestedFormat = Property(source, "response_format");
        if (requestedFormat.ValueKind == JsonValueKind.Undefined) requestedFormat = Property(Property(source, "text"), "format");
        if (requestedFormat.ValueKind == JsonValueKind.Undefined) requestedFormat = Property(Property(source, "output_config"), "format");
        var structured = body.GetValueOrDefault("document_annotation_format").ValueKind == JsonValueKind.Object;
        if (requestedFormat.ValueKind == JsonValueKind.Object)
        {
            foreach (var field in body.Keys.Where(key => key.Equals("document_annotation_format", StringComparison.OrdinalIgnoreCase)
                || key.Equals("document_annotation_prompt", StringComparison.OrdinalIgnoreCase)).ToArray()) body.Remove(field);
            var annotation = AnnotationFormat(requestedFormat);
            structured = annotation is not null;
            if (structured)
            {
                NativeMediaOptions.Set(body, "document_annotation_format", annotation);
                var prompt = string.Join("\n\n", parts.Select(part => String(part, "text")).Where(text => !string.IsNullOrWhiteSpace(text)));
                if (prompt.Length != 0) NativeMediaOptions.Set(body, "document_annotation_prompt", prompt);
            }
        }
        if (!body.Keys.Any(key => key.Equals("include_image_base64", StringComparison.OrdinalIgnoreCase)))
            NativeMediaOptions.Set(body, "include_image_base64", true);
        NativeMediaOptions.Set(body, "model", model);

        using var client = CreateClient();
        var key = ApiKey();
        var raw = new List<JsonElement>();
        var output = new List<string>();
        long pages = 0;
        decimal credits = 0;
        foreach (var document in documents)
        {
            NativeMediaOptions.Set(body, "document", document.Body);
            var response = await NativeHttp.PostAsync<Dictionary<string, JsonElement>, JsonElement>(client, "ocr", body, Bearer(key), headers, Json, ct);
            if (response.ValueKind != JsonValueKind.Object) throw new JsonException("Invalid Cortecs OCR result.");
            var safe = NativeMediaOptions.SafeResult(response, key, document.Url);
            raw.Add(safe);
            var usage = Property(safe, "usage_info");
            var pageResults = Array(Property(safe, "pages")).ToArray();
            var pageCount = Property(usage, "pages_processed");
            pages += pageCount.ValueKind == JsonValueKind.Number && pageCount.TryGetInt32(out var count) && count >= 0 ? count : pageResults.Length;
            if (decimal.TryParse(Property(usage, "credits").ToString(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var reported)) credits += reported;
            if (structured)
            {
                var annotation = Property(safe, "document_annotation");
                output.Add(annotation.ValueKind switch { JsonValueKind.String => annotation.GetString()!, JsonValueKind.Object => annotation.GetRawText(),
                    _ => throw new JsonException("Cortecs OCR did not return a structured document annotation.") });
            }
            else output.AddRange(pageResults.SelectMany(page => new[] { String(page, "header"), String(page, "markdown"), String(page, "footer") })
                .OfType<string>().Where(text => text.Length != 0));
        }
        return new($"ocr_{Guid.NewGuid():N}", model, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), string.Join("\n\n", output),
            NativeMediaOptions.Metadata(Id, new { pages_processed = pages, credits, raw }));
    }

    private static JsonObject? AnnotationFormat(JsonElement format) => String(format, "type") switch
    {
        "text" => null,
        "json_object" => new() { ["type"] = "json_object" },
        "json_schema" when Property(format, "json_schema") is { ValueKind: JsonValueKind.Object } nested
            => Schema(nested, null),
        "json_schema" => Schema(format, "document_annotation"),
        _ => throw new ProviderRequestException("Cortecs OCR requires text, json_object or json_schema output.")
    };

    private static JsonObject Schema(JsonElement format, string? fallback)
    {
        var name = String(format, "name") ?? fallback;
        var schema = Property(format, "schema");
        if (string.IsNullOrWhiteSpace(name) || schema.ValueKind != JsonValueKind.Object)
            throw new ProviderRequestException("Cortecs OCR requires a named JSON schema object.");
        var result = new JsonObject { ["name"] = name, ["schema"] = Copy(schema) };
        foreach (var field in new[] { "strict", "description" })
            if (Property(format, field) is { ValueKind: not JsonValueKind.Undefined } value) result[field] = Copy(value);
        return new() { ["type"] = "json_schema", ["json_schema"] = result };
    }

    private static OcrDocument? Document(JsonElement part)
    {
        var kind = String(part, "type");
        if (kind is not ("image_url" or "input_image" or "input_file" or "file" or "document" or "document_url" or "image")) return null;
        var source = Property(part, "source");
        var file = Property(part, "file");
        var url = String(part, "image_url") ?? String(Property(part, "image_url"), "url") ?? String(part, "document_url")
            ?? String(part, "file_url") ?? String(part, "file_data") ?? String(file, "file_url") ?? String(file, "file_data")
            ?? String(source, "url") ?? String(source, "data");
        if (url is null && (String(part, "file_id") ?? String(file, "file_id") ?? String(source, "file_id")) is { Length: > 0 } fileId)
            return new(new() { ["type"] = "file", ["file_id"] = fileId }, null);
        var image = kind is "image_url" or "input_image" or "image";
        var mime = String(source, "media_type") ?? String(part, "media_type") ?? (image ? "image/png" : "application/pdf");
        if (string.IsNullOrWhiteSpace(url)) throw new ProviderRequestException("Cortecs OCR requires a URL, base64 data, or a file ID.");
        if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = url.IndexOf(',');
            if (comma <= 5 || !url.AsSpan(0, comma).EndsWith(";base64", StringComparison.OrdinalIgnoreCase)
                || comma == url.Length - 1 || !System.Buffers.Text.Base64.IsValid(url.AsSpan(comma + 1)))
                throw new ProviderRequestException("Cortecs OCR requires a valid base64 data URL.");
            image |= url.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase);
        }
        else if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http"
            && uri.IsWellFormedOriginalString() && uri.Host.Length != 0 && uri.UserInfo.Length == 0) { }
        else if (System.Buffers.Text.Base64.IsValid(url)) url = $"data:{mime};base64,{url}";
        else throw new ProviderRequestException("Cortecs OCR requires an HTTP(S) URL or valid base64 data.");
        var field = image ? "image_url" : "document_url";
        return new(new() { ["type"] = field, [field] = url }, url);
    }

    private static MessagesResponse OcrMessage(OcrResult result) => new() { Id = result.Id, Model = result.Model, Role = "assistant",
        StopReason = "end_turn", Content = [new MessageContentBlock { Type = "text", Text = result.Text }],
        Usage = new MessagesUsage(), Metadata = result.Metadata };

    private static ResponseResult OcrResponse(OcrResult result)
    {
        var item = new { type = "message", id = $"msg_{result.Id}", role = "assistant", status = "completed",
            content = new[] { new { type = "output_text", text = result.Text, annotations = System.Array.Empty<object>() } } };
        return new() { Id = result.Id, Model = result.Model, CreatedAt = result.Created, CompletedAt = result.Created, Status = "completed",
            Output = [JsonSerializer.SerializeToElement(item)], AdditionalProperties = result.Metadata };
    }

    internal static IEnumerable<(string Url, string MediaType, string Filename)> OcrImages(ResponseResult result)
    {
        if (result.AdditionalProperties?.GetValueOrDefault(Id) is not { ValueKind: JsonValueKind.Object } metadata) yield break;
        foreach (var document in Array(Property(metadata, "raw")))
        foreach (var page in Array(Property(document, "pages")))
        foreach (var image in Array(Property(page, "images")))
        {
            if (String(image, "image_base64") is not { Length: > 0 } data) continue;
            var filename = String(image, "id") ?? "ocr-image.png";
            var mime = Path.GetExtension(filename).ToLowerInvariant() switch
            {
                ".jpg" or ".jpeg" => "image/jpeg", ".webp" => "image/webp", ".gif" => "image/gif", _ => "image/png"
            };
            if (data.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                var comma = data.IndexOf(',');
                if (comma < 0 || !data.AsSpan(0, comma).EndsWith(";base64", StringComparison.OrdinalIgnoreCase)) continue;
                var claimed = data[5..(comma - 7)].ToLowerInvariant();
                if (claimed is not ("image/png" or "image/jpeg" or "image/webp" or "image/gif")) continue;
                mime = claimed;
                data = data[(comma + 1)..];
            }
            if (data.Length != 0 && System.Buffers.Text.Base64.IsValid(data)) yield return ($"data:{mime};base64,{data}", mime, filename);
        }
    }

    private static IEnumerable<ResponseStreamPart> OcrResponseEvents(ResponseResult result)
    {
        var item = (JsonElement)result.Output.Single();
        var itemId = String(item, "id");
        var part = item.GetProperty("content")[0];
        var text = String(part, "text");
        yield return Event(new { type = "response.created", sequence_number = 0,
            response = new { id = result.Id, @object = "response", created_at = result.CreatedAt, model = result.Model, status = "in_progress", output = System.Array.Empty<object>() } });
        yield return Event(new { type = "response.output_item.added", sequence_number = 1, output_index = 0,
            item = new { type = "message", id = itemId, role = "assistant", status = "in_progress", content = System.Array.Empty<object>() } });
        yield return Event(new { type = "response.content_part.added", sequence_number = 2, item_id = itemId, output_index = 0, content_index = 0,
            part = new { type = "output_text", text = "", annotations = System.Array.Empty<object>() } });
        yield return Event(new { type = "response.output_text.delta", sequence_number = 3, item_id = itemId, output_index = 0, content_index = 0, delta = text });
        yield return Event(new { type = "response.output_text.done", sequence_number = 4, item_id = itemId, output_index = 0, content_index = 0, text });
        yield return Event(new { type = "response.content_part.done", sequence_number = 5, item_id = itemId, output_index = 0, content_index = 0, part });
        yield return Event(new { type = "response.output_item.done", sequence_number = 6, output_index = 0, item });
        yield return Event(new { type = "response.completed", sequence_number = 7, response = result });

        static ResponseStreamPart Event(object value) => OcrEvent<ResponseStreamPart>(value, ResponseJson.Default);
    }

    private static T OcrEvent<T>(object value, JsonSerializerOptions json)
        => JsonSerializer.SerializeToElement(value, json).Deserialize<T>(json)!;

    private sealed record OcrResult(string Id, string Model, long Created, string Text, Dictionary<string, JsonElement> Metadata);
    private sealed record OcrDocument(JsonObject Body, string? Url);
}
