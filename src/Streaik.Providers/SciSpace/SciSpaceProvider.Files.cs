using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Responses;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class SciSpaceProvider
{
    private const int AttachmentLimit = 32 * 1024 * 1024;
    private const string Assets = "scispace-attachments";
    private sealed record Attachment(string Location, string? Name);

    private (Dictionary<string, JsonElement> Payload, Attachment[] Attachments) Plan(ResponseRequest request, ResponseInputMessage? user,
        SessionAgentReference? previous)
    {
        var payload = Options(request);
        if (payload.ContainsKey("session_input") || payload.ContainsKey("session_reference") || payload.ContainsKey("session_id"))
            throw new ProviderRequestException("Replay the protected SciSpace session receipt to continue.", 422);
        if (payload.Remove("task_id", out var supplied) && supplied.ValueKind != JsonValueKind.Null
            && (previous is null || supplied.ValueKind != JsonValueKind.String || supplied.GetString() != previous.Session))
            throw new ProviderRequestException("SciSpace task_id must match a protected session receipt.", 403);
        if (previous is not null)
        {
            if (!TaskId(previous.Session)) throw new ProviderRequestException("Invalid SciSpace task reference.", 403);
            payload["task_id"] = Element(previous.Session);
        }

        List<string> text = [];
        List<Attachment> attachments = [];
        if (user?.Content.Text is { } plain) text.Add(plain);
        else if (user is null && request.Input?.Text is { } inputText) text.Add(inputText);
        foreach (var part in user?.Content.Parts ?? [])
        {
            switch (part)
            {
                case InputTextPart t: text.Add(t.Text); break;
                case InputFilePart { FileId: null } f when (f.FileData ?? f.FileUrl) is { Length: > 0 } location: attachments.Add(new(location, f.Filename)); break;
                case InputImagePart { FileId: null, ImageUrl: { Length: > 0 } url }: attachments.Add(new(url, null)); break;
                case InputAudioPart { FileId: null, AudioUrl: { Length: > 0 } url }: attachments.Add(new(url, null)); break;
                default: throw new ProviderRequestException("SciSpace requires inline attachments or public HTTPS URLs. Use sources for existing SciSpace file IDs.", 422);
            }
        }
        if (payload.TryGetValue("input", out var native) && native.ValueKind != JsonValueKind.Object)
            throw new ProviderRequestException("SciSpace input must be an object.", 422);
        var input = native.ValueKind == JsonValueKind.Object ? JsonObject.Create(native)! : new JsonObject();
        var query = string.Join('\n', text);
        if (string.IsNullOrWhiteSpace(query) || query.EnumerateRunes().Count() > 25_000)
            throw new ProviderRequestException("SciSpace requires a new query of up to 25,000 characters.", 422);
        // The current chat turn owns the query; everything else in the native object stays intact.
        input["query"] = query;
        payload["input"] = Element(input);
        if (attachments.Count != 0) MergeSources(new(payload), Enumerable.Repeat("", attachments.Count).ToArray());
        return (payload, [.. attachments]);
    }

    private static void MergeSources(Dictionary<string, JsonElement> body, IReadOnlyList<string> uploads)
    {
        var source = body.GetValueOrDefault("sources");
        JsonArray sources;
        if (source.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            // A files-only request turns off scholarly search; keep database selection automatic by default.
            sources = [new JsonObject { ["type"] = "papers" }];
        else if (source.ValueKind == JsonValueKind.Array && source.GetArrayLength() > 0)
            sources = JsonNode.Parse(source.GetRawText())!.AsArray();
        else throw new ProviderRequestException("SciSpace sources must be a non-empty array.", 422);

        JsonObject? files = null;
        var papers = false;
        foreach (var item in sources)
        {
            if (item is not JsonObject record || record["type"] is not JsonValue kind || !kind.TryGetValue<string>(out var type))
                throw new ProviderRequestException("Invalid SciSpace source.", 422);
            if (type == "files" && files is null) files = record;
            else if (type == "papers" && !papers) papers = true;
            else throw new ProviderRequestException("SciSpace accepts one files source and one papers source.", 422);
        }
        if (files is null) { files = new JsonObject { ["type"] = "files" }; sources.Add(files); }
        if (files["ids"] is not (null or JsonArray) || files["paths"] is not (null or JsonArray))
            throw new ProviderRequestException("SciSpace file source IDs and paths must be arrays.", 422);
        var ids = files["ids"] as JsonArray ?? [];
        if (uploads.Count + ids.Count + ((files["paths"] as JsonArray)?.Count ?? 0) > 10)
            throw new ProviderRequestException("SciSpace accepts up to ten file IDs, paths and attachments per run.", 422);
        foreach (var id in uploads) ids.Add(id);
        if (files["ids"] is null) files["ids"] = ids;
        body["sources"] = Element(sources);
    }

    private static async Task<EmbeddedAttachment> ReadAttachmentAsync(HttpClient delivery, Attachment attachment, int limit, CancellationToken ct)
    {
        var (location, name) = attachment;
        if (limit <= 0) throw new ProviderRequestException("SciSpace attachments exceed the upload limit.", 413);
        if (Uri.TryCreate(location, UriKind.Absolute, out var url) && url.Scheme is "https" or "http")
        {
            var (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, location, "application/octet-stream", limit, ct);
            return EmbeddedAttachment.FromBase64(data, mime, name ?? Uri.UnescapeDataString(url.Segments.LastOrDefault() ?? ""));
        }
        if (location.Length > (limit + 2L) / 3 * 4 + 256) throw new ProviderRequestException("SciSpace attachments exceed the upload limit.", 413);
        var file = location.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? EmbeddedAttachment.FromDataUrl(location, name)
            : EmbeddedAttachment.FromBase64(location, null, name);
        if (file.Bytes.Length > limit) throw new ProviderRequestException("SciSpace attachments exceed the upload limit.", 413);
        return file;
    }

    private static async Task<string> UploadAsync(HttpClient client, string key, EmbeddedAttachment file, CancellationToken ct)
    {
        var name = file.Filename.Normalize();
        if (Encoding.UTF8.GetByteCount(name) > 255) name = $"attachment{Path.GetExtension(name) switch { { Length: <= 16 } extension => extension, _ => ".bin" }}";
        var path = $"/streaik/{Guid.NewGuid():N}/{name}";
        using var form = new MultipartFormDataContent { { new StringContent(path), "path" } };
        AddFile(form, "file", new MemoryStream(file.Bytes, writable: false), file.MediaType, name);
        using var request = Request(HttpMethod.Post, Files, key, content: form);
        var fileId = String(await SendJsonAsync(client, request, ct), "id");
        return FileId(fileId) ? fileId! : throw new JsonException("SciSpace did not return an uploaded file ID.");
    }

    private static async Task<string[]> CleanupAsync(HttpClient client, string key, IEnumerable<string> temporary)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        List<string> remaining = [];
        foreach (var id in temporary.Where(FileId).Distinct(StringComparer.Ordinal))
        {
            try
            {
                using var request = Request(HttpMethod.Delete, $"{Files}/{id}", key);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.NotFound) remaining.Add(id);
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException) { remaining.Add(id); }
        }
        return [.. remaining];
    }
}
