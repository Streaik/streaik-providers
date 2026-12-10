using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class AgentContainerProvider
{
    private const int MaxFileBytes = 16 * 1024 * 1024;
    private const int MaxFiles = 16;

    private async Task AddFilesAsync(HttpClient client, string key, Dictionary<string, JsonElement> options, Dictionary<string, JsonElement> body,
        (string? Name, string Location)[] attachments, CancellationToken ct)
    {
        var configured = options.GetValueOrDefault("inputFiles");
        if (attachments.Length == 0)
        {
            if (configured.ValueKind != JsonValueKind.Undefined) body["inputFiles"] = configured;
            return;
        }
        if (configured.ValueKind is not (JsonValueKind.Array or JsonValueKind.Undefined or JsonValueKind.Null))
            throw new ProviderRequestException("AgentContainer inputFiles must be an array when uploading attachments.", 422);
        if (attachments.Length > MaxFiles) throw new ProviderRequestException("Too many AgentContainer attachments.", 413);
        using var transfer = clients.CreateClient(TransferClient);
        var files = Array(configured).ToList();
        foreach (var (name, location) in attachments)
        {
            var file = await ReadAttachmentAsync(transfer, name, location, ct);
            var prepared = await Send(client, key, HttpMethod.Post, "uploads/prepare",
                new { filename = file.Filename, contentType = file.MediaType, sizeBytes = file.Bytes.LongLength }, null, ct);
            var uploadId = String(prepared, "uploadId") ?? throw new JsonException("AgentContainer omitted the upload ID.");
            var url = PublicMediaDelivery.RequirePublicHttpsUri(String(prepared, "uploadUrl"));
            var method = (String(prepared, "method") ?? "PUT").ToUpperInvariant();
            using var upload = new HttpRequestMessage(method switch
            {
                "PUT" => HttpMethod.Put, "POST" => HttpMethod.Post, _ => throw new JsonException("Unsupported AgentContainer upload method.")
            }, url);
            if (method == "POST") upload.Content = file.Multipart();
            else
            {
                upload.Content = new ByteArrayContent(file.Bytes);
                upload.Content.Headers.ContentType = new MediaTypeHeaderValue(file.MediaType);
            }
            if (Property(prepared, "headers") is { ValueKind: JsonValueKind.Object } provided)
                foreach (var header in provided.EnumerateObject())
                {
                    if (header.Value.ValueKind != JsonValueKind.String || header.Value.GetString() is not { } value || value.Any(char.IsControl)
                        || value.Contains(key, StringComparison.Ordinal) || ProviderErrorText.IsCredentialHeader(header.Name)) continue;
                    if (header.Name.StartsWith("x-amz-", StringComparison.OrdinalIgnoreCase) || header.Name.StartsWith("x-goog-", StringComparison.OrdinalIgnoreCase)
                        || header.Name.Equals("Content-MD5", StringComparison.OrdinalIgnoreCase) || header.Name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!upload.Headers.TryAddWithoutValidation(header.Name, value) && method == "PUT")
                        {
                            upload.Content.Headers.Remove(header.Name);
                            upload.Content.Headers.TryAddWithoutValidation(header.Name, value);
                        }
                    }
                }
            using var reply = await transfer.SendAsync(upload, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!reply.IsSuccessStatusCode) throw new HttpRequestException("AgentContainer direct upload failed.", null, reply.StatusCode);
            var complete = new Dictionary<string, string> { ["uploadId"] = uploadId };
            if (method == "POST")
            {
                var receipt = await reply.Content.ReadFromJsonAsync<JsonElement>(Json, ct);
                complete["storageId"] = String(receipt, "storageId") ?? String(receipt, "storage_id")
                    ?? throw new JsonException("AgentContainer omitted the storage ID.");
            }
            var completed = await Send(client, key, HttpMethod.Post, "uploads/complete", complete, null, ct);
            var id = String(completed, "id") ?? throw new JsonException("AgentContainer omitted the uploaded file ID.");
            files.Add(Element(new { fileId = id, snapshot = "include" }));
        }
        body["inputFiles"] = Element(files);
    }

    private static async Task<EmbeddedAttachment> ReadAttachmentAsync(HttpClient transfer, string? name, string location, CancellationToken ct)
    {
        if (location.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            var url = PublicMediaDelivery.RequirePublicHttpsUri(location);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using var response = await transfer.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode) throw new ProviderRequestException("Could not retrieve the AgentContainer attachment.", 422);
            var data = await ReadBase64Async(response.Content, ct);
            return EmbeddedAttachment.FromBase64(data, response.Content.Headers.ContentType?.MediaType, name ?? url.Segments.LastOrDefault());
        }
        if (location.Length > ((MaxFileBytes + 2) / 3 * 4) + 512)
            throw new ProviderRequestException("AgentContainer attachment exceeds the inline size limit.", 413);
        var file = location.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? EmbeddedAttachment.FromDataUrl(location, name)
            : EmbeddedAttachment.FromBase64(location, null, name);
        if (file.Bytes.Length > MaxFileBytes) throw new ProviderRequestException("AgentContainer attachment exceeds the inline size limit.", 413);
        return file;
    }

    private static async IAsyncEnumerable<JsonElement> OutputFilesAsync(HttpClient client, string key, string taskId,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var path = $"tasks/{Escape(taskId)}/files";
        var count = 0;
        await foreach (var row in Pages(client, key, path, null, ct))
        {
            if (String(row, "id") is not { } id || !ValidId(id)) continue;
            if (++count > MaxFiles) throw new ProviderRequestException("Too many AgentContainer output files.", 413);
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{path}/{Escape(id)}");
            request.Headers.Authorization = new("Bearer", key);
            using var download = await NativeHttp.SendAsync(client, request, ct);
            var data = await ReadBase64Async(download.Content, ct);
            var media = download.Content.Headers.ContentType?.MediaType;
            if (media is null or "application/octet-stream") media = String(row, "contentType");
            if (!MediaTypeHeaderValue.TryParse(media, out var type)) type = new("application/octet-stream");
            yield return Element(new { id, name = String(row, "filename") ?? id, media_type = type.MediaType,
                url = $"data:{type.MediaType};base64,{data}", raw = Safe(row, key) });
        }
    }

    private static async Task<string> ReadBase64Async(HttpContent content, CancellationToken ct)
    {
        if (content.Headers.ContentLength > MaxFileBytes) throw new ProviderRequestException("AgentContainer file exceeds the inline size limit.", 413);
        await using var stream = await content.ReadAsStreamAsync(ct);
        return await BoundedBase64Async(stream, MaxFileBytes, ct);
    }
}
