using System.Net.Http.Headers;
using System.Text;
using Streaik.Responses;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class RushProvider
{
    // Leave room for base64 expansion, JSON escaping, and the rest of the 32 MB Rush request.
    private const int InlineBytes = 3 * 1024 * 1024;
    private const int TextBytes = 256 * 1024;

    private async Task<object> InputAsync(HttpClient client, string path, string key, ResponseInputMessage? user,
        string? text, CancellationToken ct)
    {
        if ((user?.Content.Text ?? text) is { } plain)
        {
            ValidateText(plain);
            return plain;
        }

        List<object> blocks = [];
        List<(int Index, EmbeddedAttachment File, string Type)> embedded = [];
        List<string> textBlocks = [];
        foreach (var part in user?.Content.Parts ?? [])
        {
            switch (part)
            {
                case InputTextPart t when !string.IsNullOrWhiteSpace(t.Text):
                    textBlocks.Add(t.Text);
                    blocks.Add(new { type = "text", text = t.Text });
                    break;
                case InputTextPart: break;
                case InputImagePart image: AddFile("image", image.ImageUrl, image.FileId, null); break;
                case InputAudioPart audio: AddFile("file", audio.AudioUrl, audio.FileId, null); break;
                case InputFilePart file:
                    AddFile("file", file.FileUrl ?? file.FileData, file.FileId, file.Filename,
                        file.FileUrl is null && file.FileData is not null);
                    break;
                default: throw new ProviderRequestException("Rush accepts text, images and file attachments.", 422);
            }
        }
        ValidateText(string.Join("\n\n", textBlocks));
        if (embedded.Sum(entry => (long)entry.File.Bytes.Length) > InlineBytes)
        {
            using var uploads = Client(UploadClient);
            foreach (var batch in embedded.Chunk(50))
            {
                using var prepare = NativeHttp.Post(path + "/files", new { files = batch.Select(entry => new
                    { name = entry.File.Filename, mime_type = entry.File.MediaType }).ToArray() }, NativeHttp.Bearer(key), EmptyHeaders, Json, "application/json");
                var prepared = await ReadAsync(client, prepare, ct);
                var files = Array(Property(prepared, "files")).ToArray();
                if (files.Length != batch.Length) throw new IOException("Rush did not return one upload URL per file.");
                for (var i = 0; i < batch.Length; ++i)
                {
                    var (index, file, _) = batch[i];
                    var ticket = files[i];
                    var id = RequiredId(ticket, "id");
                    if (!Guid.TryParseExact(id, "D", out _) || String(ticket, "name") != file.Filename || String(ticket, "mime_type") != file.MediaType)
                        throw new IOException("Rush returned an invalid upload ticket.");
                    using var put = new HttpRequestMessage(HttpMethod.Put, PublicMediaDelivery.RequirePublicHttpsUri(String(ticket, "upload_url")));
                    put.Content = new ByteArrayContent(file.Bytes);
                    put.Content.Headers.ContentType = new MediaTypeHeaderValue(file.MediaType);
                    // This isolated client sends bytes to storage, not the Rush authorization header.
                    using var uploaded = await uploads.SendAsync(put, HttpCompletionOption.ResponseHeadersRead, ct);
                    if (!uploaded.IsSuccessStatusCode) throw new IOException("Rush attachment upload failed.");
                    blocks[index] = FileBlock("file", null, new { type = "file", file_id = id });
                }
            }
        }
        else
        {
            foreach (var (index, file, type) in embedded)
                blocks[index] = FileBlock(type, file.Filename, new { type = "base64", media_type = file.MediaType, data = Convert.ToBase64String(file.Bytes) });
        }
        return blocks;

        void AddFile(string type, string? location, string? id, string? name, bool inline = false)
        {
            if (name is not null && (string.IsNullOrWhiteSpace(name) || name.Length > 255 || name.StartsWith('.')
                || name.Contains("..", StringComparison.Ordinal) || name.Any(c => c is '/' or '\\' || char.IsControl(c))))
                throw new ProviderRequestException("Rush attachments require a valid file name without path segments.", 422);
            if (id is not null && location is null && Guid.TryParseExact(id, "D", out _))
                blocks.Add(FileBlock("file", name, new { type = "file", file_id = id }));
            else if (id is null && location is { Length: > 0 })
            {
                EmbeddedAttachment file;
                if (location.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) file = EmbeddedAttachment.FromDataUrl(location, name);
                else if (inline) file = EmbeddedAttachment.FromBase64(location, FileMime(name), name);
                else if (Uri.TryCreate(location, UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps && url.UserInfo.Length == 0)
                {
                    blocks.Add(FileBlock(type, name, new { type = "url", url = location }));
                    return;
                }
                else throw InvalidFile();

                var mime = file.MediaType;
                var image = mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase);
                if (type == "image" && !image) throw InvalidFile();
                var filename = name ?? $"input-{blocks.Count + 1}" + Path.GetExtension(file.Filename);
                blocks.Add(string.Empty); // filled after choosing inline data or storage uploads
                embedded.Add((blocks.Count - 1, file with { Filename = filename }, image ? "image" : mime == "application/pdf" ? "document" : "file"));
            }
            else throw InvalidFile();
        }
    }

    private static ProviderRequestException InvalidFile() => new("Use a public HTTPS attachment, base64 data, or a Rush file ID.", 422);

    private static object FileBlock(string type, string? name, object source) => name is null
        ? new { type, source } : new { type, name, source };

    private static void ValidateText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new ProviderRequestException("Rush requires at least one text block.", 422);
        if (Encoding.UTF8.GetByteCount(text) > TextBytes) throw new ProviderRequestException("Rush text input cannot exceed 256 KiB.", 422);
    }

    private static string? FileMime(string? name) => Path.GetExtension(name)?.ToLowerInvariant() switch
    {
        ".pdf" => "application/pdf", ".txt" or ".log" or ".md" => "text/plain", ".csv" => "text/csv", ".json" => "application/json",
        ".jpg" or ".jpeg" => "image/jpeg", ".png" => "image/png", ".gif" => "image/gif", ".webp" => "image/webp", _ => null
    };
}
