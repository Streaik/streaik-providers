using System.Buffers.Text;
using System.Text.Json;
using Streaik.Responses;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Cursor;

internal sealed partial class CursorProvider
{
    private const int ImageLimit = 15 * 1024 * 1024;

    private static Dictionary<string, JsonElement> Prompt(ResponseRequest request, JsonElement native)
    {
        var choices = native.ValueKind == JsonValueKind.Undefined ? [] : Fields(native, "prompt");
        var messages = (request.Input?.Items ?? []).OfType<ResponseInputMessage>().ToArray();
        var user = messages.LastOrDefault(message => message.Role == ResponseRole.User);
        var text = request.Input?.Text ?? (user is null ? null : Text(user));
        List<JsonElement> images = [];
        if (choices.TryGetValue("images", out var rawImages))
        {
            if (rawImages.ValueKind != JsonValueKind.Array) throw new ProviderRequestException("Cursor prompt.images must be an array.");
            images.AddRange(rawImages.EnumerateArray());
        }
        foreach (var part in user?.Content.Parts ?? [])
        {
            if (part is InputTextPart) continue;
            var data = part switch
            {
                InputImagePart image => image.ImageUrl,
                InputFilePart file => file.FileData ?? file.FileUrl,
                _ => null
            };
            if (data is null) throw new ProviderRequestException("Cursor prompt attachments must be inline images or HTTPS image URLs.", 422);
            if (data.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                images.Add(Element(new { url = PublicMediaDelivery.RequirePublicHttpsUri(data).AbsoluteUri }));
                continue;
            }
            var comma = data.IndexOf(',');
            if (!data.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) || comma is < 12 or > 80
                || !data[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
                throw new ProviderRequestException("Cursor inline images require an image data URL.");
            var mime = data[5..(comma - 7)].ToLowerInvariant();
            var bytes = data[(comma + 1)..];
            if (mime is not ("image/png" or "image/jpeg" or "image/gif" or "image/webp") || !Base64.IsValid(bytes, out var length) || length == 0 || length > ImageLimit)
                throw new ProviderRequestException("Cursor supports PNG, JPEG, GIF or WebP images up to 15 MiB.");
            images.Add(Element(new { data = bytes, mimeType = mime }));
        }
        if (images.Count > 5) throw new ProviderRequestException("Cursor allows at most five images per prompt.");
        if (string.IsNullOrWhiteSpace(text) && choices.GetValueOrDefault("text") is { ValueKind: JsonValueKind.String } existing) text = existing.GetString();
        if (string.IsNullOrWhiteSpace(text) && images.Count == 0) throw new ProviderRequestException("Cursor requires a user prompt or image.");
        var instructions = messages.Where(message => message.Role.ToString() is "Developer" or "System").Select(Text)
            .Prepend(request.Instructions).Where(value => !string.IsNullOrWhiteSpace(value)).Distinct().ToArray();
        if (instructions.Length != 0) text = string.Join('\n', instructions) + "\n\n" + text;
        NativeMediaOptions.Set(choices, "text", text ?? "");
        if (images.Count != 0) NativeMediaOptions.Set(choices, "images", images);
        return choices;
    }

    private static string Text(ResponseInputMessage message) => message.Content.Text
        ?? string.Join('\n', (message.Content.Parts ?? []).OfType<InputTextPart>().Select(part => part.Text));

    private static string? ReceiptAgent(ResponseRequest request, string model)
    {
        foreach (var item in (request.Input?.Items ?? []).AsEnumerable().Reverse())
        {
            JsonElement raw = item switch
            {
                ResponseMcpCallItem { ServerLabel: Id, Name: ReceiptName, Output: { } value } => value,
                ResponseFunctionCallOutputItem { CallId: { } call, Output: { } value } when call.StartsWith(ReceiptPrefix, StringComparison.Ordinal) => Element(value),
                _ => default
            };
            if (Identity(raw, model) is { } id) return id;
        }
        return null;
    }

    private static string? Identity(JsonElement raw, string model, int depth = 0)
    {
        if (depth > 4) return null;
        if (raw.ValueKind == JsonValueKind.String)
        {
            try { return Identity(JsonSerializer.Deserialize<JsonElement>(raw.GetString()!, Json), model, depth + 1); }
            catch (JsonException) { return null; }
        }
        if (String(raw, "agentId") is { } id)
        {
            if (String(raw, "model") is { } saved && model != "default" && saved != model && saved != Id + "/" + model) return null;
            return ValidId(id) ? id : throw new ProviderRequestException("Invalid Cursor agent ID in replay receipt.");
        }
        foreach (var key in new[] { "structuredContent", "cursor", "output", "identity", "metadata" })
            if (Identity(Property(raw, key), model, depth + 1) is { } nested) return nested;
        foreach (var part in MediaHttp.Array(Property(raw, "content")))
            if (Identity(Property(part, "text"), model, depth + 1) is { } nested) return nested;
        return null;
    }
}
