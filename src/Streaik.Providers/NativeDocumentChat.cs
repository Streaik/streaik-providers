using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.ChatCompletions.Models;

namespace Streaik.Providers;

// Document services share the existing Chat Completions attachment representation.
internal static class NativeDocumentChat
{
    internal static ChatMessageContent LatestUser(ChatCompletionOptions request) => request.Messages
        .LastOrDefault(message => message.Role == "user")?.Content
        ?? throw new ProviderRequestException("A user message is required.", 422);

    internal static Document[] Read(ChatCompletionOptions request, bool allowUrl, bool providerValidatesUrl = false, bool required = true)
    {
        var files = (LatestUser(request).Parts ?? []).Where(part => part is ChatMessageFilePart or ChatMessageImagePart)
            .Select((part, index) => ReadFile(part, index, allowUrl, providerValidatesUrl)).ToArray();
        if (required && files.Length == 0) throw new ProviderRequestException("OCR requires a document or image in the latest user message.", 422);
        return files;
    }

    internal static Dictionary<string, JsonElement> Options(ChatCompletionOptions request, string provider, string[] controlled,
        string? nativeFieldAlsoUsedByChat = null)
    {
        var reserved = JsonSerializerOptions.Web.GetTypeInfo(typeof(ChatCompletionOptions)).Properties.Where(property => !property.IsExtensionData)
            .Select(property => property.Name).Concat(controlled).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (nativeFieldAlsoUsedByChat is not null) reserved.Remove(nativeFieldAlsoUsedByChat);
        reserved.UnionWith(["input", "store", "background", "conversation", "previous_response_id"]);
        var options = request.AdditionalProperties;
        var fields = options?.GetValueOrDefault("providerMetadata") is { ValueKind: JsonValueKind.Object } legacy
            && legacy.TryGetProperty(provider, out var value)
            ? NativeMediaOptions.ReadScoped(provider, new Dictionary<string, JsonElement> { [provider] = value }, reserved)
            : new(StringComparer.Ordinal);
        foreach (var (name, field) in NativeMediaOptions.Read(provider, options, reserved)) fields[name] = field;
        return fields;
    }

    internal static Document ReadFile(ChatMessageContentPart part, int index, bool allowUrl, bool providerValidatesUrl = false)
    {
        var (value, filename) = part switch
        {
            ChatMessageFilePart { File: { FileId: null, FileData: { } content } file } => (content.Trim(), file.Filename),
            ChatMessageImagePart { ImageUrl.Url: { } content } => (content.Trim(), null),
            _ => throw new ProviderRequestException("OCR does not accept a file ID.", 422)
        };
        filename ??= $"document-{index + 1}";
        if (Uri.TryCreate(value, UriKind.Absolute, out var url) && url.Scheme is "http" or "https")
        {
            if (!allowUrl)
                throw new ProviderRequestException("OCR requires inline document data.", 422);
            if (url.UserInfo.Length != 0 || providerValidatesUrl && !url.IsWellFormedOriginalString())
                throw new ProviderRequestException("OCR requires a document URL without embedded credentials.", 422);
            if (!providerValidatesUrl && (url.Scheme != "https" || url.Port != 443))
                throw new ProviderRequestException("OCR document URLs must use HTTPS on port 443.", 422);
            return new(filename, null, value, null);
        }
        var fileData = value.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? EmbeddedAttachment.FromDataUrl(value, filename)
            : EmbeddedAttachment.FromBase64(value, "application/octet-stream", filename);
        return new(filename, Convert.ToBase64String(fileData.Bytes), null, fileData.MediaType);
    }

    internal static async Task<ChatCompletion> PostFilesAsync(HttpClient client, string provider, string model,
        string path, string keyHeader, string key, IReadOnlyDictionary<string, string> headers, Document[] documents,
        string fileField, JsonObject fields, string textField, CancellationToken ct)
    {
        var files = new List<object>();
        var texts = new List<string>();
        foreach (var file in documents)
        {
            using var form = EmbeddedAttachment.FromBase64(file.Base64!, file.MediaType, file.Filename).Multipart(fieldName: fileField);
            MediaHttp.AddFields(form, fields);
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = form };
            request.Headers.Add(keyHeader, key);
            NativeHttp.ApplyHeaders(request, headers);
            using var upstream = await NativeHttp.SendAsync(client, request, ct);
            var response = NativeMediaOptions.SafeResult(await NativeHttp.ReadAsync<JsonElement>(upstream, MediaHttp.Json, ct), key);
            texts.Add(MediaHttp.String(response, textField) ?? throw new JsonException($"Missing {provider} document content."));
            files.Add(new { file.Filename, file.MediaType, response });
        }
        return NativeTextTask.Result(model, provider, string.Join("\n\n", texts), new { files });
    }

    internal sealed record Document(string Filename, string? Base64, string? Url, string? MediaType);
}
