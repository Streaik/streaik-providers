using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.ByteIT;

internal sealed partial class ByteITProvider
{
    private static DocumentInput? Document(JsonElement part)
    {
        var kind = String(part, "type");
        if (kind is "text" or "input_text") return null;
        if (kind is not ("file" or "input_file" or "document" or "document_url" or "image" or "image_url" or "input_image"))
            throw new ProviderRequestException("ByteIT accepts only text, images and documents in the latest user message.", 422);
        var source = Property(part, "source");
        var file = Property(part, "file");
        var location = String(part, "file_url") ?? String(part, "file_data") ?? String(file, "file_url") ?? String(file, "file_data")
            ?? String(part, "image_url") ?? String(Property(part, "image_url"), "url") ?? String(part, "document_url")
            ?? String(source, "url") ?? String(source, "data");
        return new(location ?? throw new ProviderRequestException("ByteIT requires inline files or public HTTPS URLs, not a file ID."),
            String(source, "media_type") ?? String(part, "media_type"), String(part, "filename") ?? String(file, "filename") ?? String(part, "title"));
    }

    private static async Task<MultipartFormDataContent> UploadAsync(DocumentInput[] files, string kind, JsonObject options, HttpClient delivery, CancellationToken ct)
    {
        var form = new MultipartFormDataContent();
        try
        {
            foreach (var (name, value) in options)
            {
                if (name is "file" or "files" or "parse_job_id" or "include_extras" || kind == "parse" && name is "schema" or "extraction_complexity") continue;
                form.Add(new StringContent(value is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : value?.ToJsonString() ?? "null"), name);
            }
            if (kind == "parse")
            {
                if (!options.ContainsKey("output_format")) form.Add(new StringContent("md"), "output_format");
                if (!options.ContainsKey("input_connector")) form.Add(new StringContent("localfile"), "input_connector");
            }
            var remaining = Limit;
            for (var index = 0; index < files.Length; index++)
            {
                var (bytes, mime, filename) = await ReadFileAsync(files[index], delivery, index, remaining, ct);
                remaining -= bytes.Length;
                var content = new ByteArrayContent(bytes);
                content.Headers.ContentType = new(mime);
                form.Add(content, kind == "custom" ? "files" : "file", filename);
            }
            return form;
        }
        catch { form.Dispose(); throw; }
    }

    private static async Task<(byte[] Bytes, string Mime, string Filename)> ReadFileAsync(DocumentInput file, HttpClient delivery, int index, int limit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var data = file.Location;
        var mime = file.Mime;
        var filename = SafeName(file.Name);
        byte[] bytes;
        if (Uri.TryCreate(data, UriKind.Absolute, out var url) && url.Scheme is "https" or "http")
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, PublicMediaDelivery.RequirePublicHttpsUri(data));
            using var response = await NativeHttp.SendAsync(delivery, request, ct);
            var contentType = response.Content.Headers.ContentType?.MediaType;
            if (contentType is not (null or "application/octet-stream")) mime = contentType;
            filename ??= SafeName(Uri.UnescapeDataString(url.Segments.LastOrDefault() ?? ""));
            bytes = await ReadBytesAsync(response, limit, ct);
        }
        else
        {
            if (data.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                var comma = data.IndexOf(',');
                if (comma <= 12 || !data[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
                    throw new ProviderRequestException("ByteIT files must use base64 data URLs.");
                mime = data[5..(comma - 7)];
                data = data[(comma + 1)..];
            }
            if (data.Length > (limit + 2L) / 3 * 4) throw new ProviderRequestException("ByteIT uploads exceed 50 MiB.", 413);
            try { bytes = Convert.FromBase64String(data); }
            catch (FormatException) { throw new ProviderRequestException("ByteIT received invalid base64 file data."); }
        }
        if (bytes.Length == 0) throw new ProviderRequestException("ByteIT files cannot be empty.");
        if (bytes.Length > limit) throw new ProviderRequestException("ByteIT uploads exceed 50 MiB.", 413);
        if (mime is not null && !MediaTypeHeaderValue.TryParse(mime, out _)) throw new ProviderRequestException("Invalid ByteIT file media type.", 415);
        return (bytes, mime ?? "application/octet-stream", filename ?? $"document-{index + 1}.{FileExtension(mime)}");
    }

    private static async Task<byte[]> ReadBytesAsync(HttpResponseMessage response, int limit, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength > limit) throw new ProviderRequestException("ByteIT document data exceeds the inline size limit.", 413);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        for (var n = await stream.ReadAsync(chunk, ct); n > 0; n = await stream.ReadAsync(chunk, ct))
        {
            if (buffer.Length + n > limit) throw new ProviderRequestException("ByteIT document data exceeds the inline size limit.", 413);
            buffer.Write(chunk, 0, n);
        }
        return buffer.ToArray();
    }

    private static string? SafeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var leaf = name[(Math.Max(name.LastIndexOf('/'), name.LastIndexOf('\\')) + 1)..];
        return leaf is { Length: > 0 and <= 240 } && leaf is not ("." or "..") && !leaf.Any(char.IsControl) ? leaf : null;
    }

    private static string FileExtension(string? mime) => mime switch
    {
        "application/pdf" => "pdf", "image/jpeg" => "jpg", "image/tiff" => "tiff", "image/png" => "png", "image/bmp" => "bmp",
        "application/msword" => "doc", "application/rtf" or "text/rtf" => "rtf", "text/plain" => "txt", "text/markdown" => "md",
        "text/html" => "html", "application/json" => "json", "application/xml" or "text/xml" => "xml", "application/vnd.ms-excel" => "xls",
        "application/vnd.oasis.opendocument.text" => "odt", "application/vnd.openxmlformats-officedocument.wordprocessingml.document" => "docx",
        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" => "xlsx",
        "application/vnd.openxmlformats-officedocument.presentationml.presentation" => "pptx",
        _ => throw new ProviderRequestException("ByteIT requires a filename for this media type.")
    };
}
