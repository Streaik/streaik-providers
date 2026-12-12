using System.Net.Http.Headers;
using System.Text.Json;

namespace Streaik.Providers;

internal sealed record EmbeddedAttachment(string Filename, string MediaType, byte[] Bytes)
{
    public static string HistoryText(string? filename) => string.IsNullOrWhiteSpace(filename)
        ? "Previously attached file (not uploaded again)."
        : $"Previously attached file (not uploaded again): {JsonSerializer.Serialize(filename, JsonSerializerOptions.Web)}";

    public static EmbeddedAttachment FromDataUrl(string url, string? filename)
    {
        var comma = url.IndexOf(',');
        if (comma <= 12 || !url.AsSpan(0, comma).EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
            throw new ProviderRequestException("Attachments must use a base64 data URL.", 422);
        return FromBase64(url[(comma + 1)..], url[5..(comma - 7)], filename);
    }

    public static EmbeddedAttachment FromBase64(string data, string? mediaType, string? filename)
    {
        try { return Create(Convert.FromBase64String(data), mediaType, filename); }
        catch (FormatException) { throw new ProviderRequestException("An attachment contains invalid base64 data.", 422); }
    }

    public static EmbeddedAttachment Create(byte[] bytes, string? mediaType, string? filename)
    {
        if (bytes.Length == 0) throw new ProviderRequestException("An attachment is empty.", 422);
        var media = MediaTypeHeaderValue.TryParse(mediaType, out var parsed) && parsed.MediaType is { } value && !value.Contains('*')
            ? value : "application/octet-stream";
        var leaf = (filename ?? "").Split('/', '\\')[^1];
        leaf = new string(leaf.Where(c => !char.IsControl(c) && c is not ('"' or ':' or '\u2028' or '\u2029')).ToArray()).Trim();
        if (leaf is "" or "." or "..") leaf = "attachment" + (media.ToLowerInvariant() switch
        {
            "application/pdf" => ".pdf", "image/png" => ".png", "image/jpeg" => ".jpg", "image/webp" => ".webp",
            "image/gif" => ".gif", "text/plain" => ".txt", "text/csv" => ".csv",
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document" => ".docx",
            "application/vnd.openxmlformats-officedocument.wordprocessingml.template" => ".dotx", _ => ".bin"
        });
        // Leave room for the unique prefix used in a shared interpreter container.
        if (leaf.Length > 120) leaf = leaf[..85] + leaf[^30..];
        return new(leaf, media, bytes);
    }

    public MultipartFormDataContent Multipart(string? filename = null, string fieldName = "file")
    {
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(Bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue(MediaType);
        form.Add(file, fieldName, filename ?? Filename);
        return form;
    }
}
