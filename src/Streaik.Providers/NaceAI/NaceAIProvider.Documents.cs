using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.NaceAI;

internal sealed partial class NaceAIProvider
{
    private const int UploadLimit = 64 * 1024 * 1024;
    private static readonly Dictionary<string, (string Path, string? Mode)> DocumentModels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["parse"] = ("parse", "low"), ["parse-medium"] = ("parse", "medium"), ["parse-high"] = ("parse", "high"),
        ["classify"] = ("classify", null), ["split"] = ("split", null), ["extract"] = ("extract", null), ["ground"] = ("ground", null)
    };

    private async IAsyncEnumerable<ResponseStreamPart> DocumentsAsync(string model, string text, IEnumerable<ResponseContentPart> parts,
        JsonElement format, Dictionary<string, JsonElement> body, AgentResponses wire, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var (operation, mode) = DocumentModels[model];
        ApplySchema(format, operation == "extract" ? "schema" : null, body, "schema_id");
        if (mode is not null)
        {
            NativeVideoMedia.Default(body, "parse_mode", mode);
            NativeVideoMedia.Default(body, "output", new { formats = new[] { "markdown" } });
        }
        if (operation == "ground" && !body.ContainsKey("targets"))
        {
            if (string.IsNullOrWhiteSpace(text)) throw new ProviderRequestException("NaceAI ground requires a claim or native targets.");
            NativeMediaOptions.Set(body, "targets", new[] { new { id = "claim-1", text } });
        }
        var files = parts.Where(part => part is InputFilePart or InputImagePart).ToArray();
        var sources = new List<(string Name, JsonElement Source)>();
        if (body.Remove("source", out var source))
        {
            if (source.ValueKind != JsonValueKind.Object || files.Length > 0)
                throw new ProviderRequestException("Supply a native NaceAI source object or attached documents, not both.");
            if (String(source, "type") == "url") _ = PublicMediaDelivery.RequirePublicHttpsUri(String(source, "url") ?? "");
            sources.Add((String(source, "file_name") ?? "source", source));
        }
        if (sources.Count == 0 && files.Length == 0) throw new ProviderRequestException("NaceAI requires a document or native source.");
        yield return wire.Created();
        for (var index = 0; index < files.Length; index++) sources.Add(await DocumentSourceAsync(files[index], index, ct));

        var results = new List<JsonElement>();
        foreach (var (name, document) in sources)
        {
            NativeMediaOptions.Set(body, "source", document);
            var toolId = $"naceai-document-{Guid.NewGuid():N}";
            var arguments = new { model, operation, document = name };
            var toolIndex = wire.NextIndex;
            yield return wire.StartTool(new() { Id = toolId, Name = DocumentTool, ServerLabel = Id, Status = "in_progress",
                Arguments = JsonSerializer.Serialize(arguments, Json) });
            var job = Safe(await RunDocumentAsync(operation, body, sources.Count == 1 ? headers : null, ct));
            results.Add(job);
            var failed = String(job, "status") != "succeeded";
            yield return wire.EndTool(toolIndex, AgentWireMetadata.Activity(Id, toolId, DocumentTool, job, arguments, failed));
            if (failed)
            {
                yield return wire.Failed(new { operation, jobs = results }, "NaceAI did not complete the document job.");
                yield break;
            }
            if (DocumentText(operation, job) is { Length: > 0 } rendered)
                foreach (var evt in wire.Text(rendered)) yield return evt;
        }
        yield return wire.Finished(new { operation, jobs = results });
    }

    private async Task<JsonElement> RunDocumentAsync(string operation, Dictionary<string, JsonElement> body,
        IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
    {
        var requestHeaders = headers?.ToDictionary(StringComparer.OrdinalIgnoreCase) ?? new(StringComparer.OrdinalIgnoreCase);
        requestHeaders.TryAdd("Idempotency-Key", Guid.NewGuid().ToString("N"));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        var (job, _) = await SendJsonAsync(HttpMethod.Post, $"v1/documents/{operation}?wait_seconds=60", body, requestHeaders, deadline.Token);
        var id = String(job, "job_id");
        var path = NativeVideoMedia.ValidId(id) ? "v1/documents/jobs/" + Uri.EscapeDataString(id!) : null;
        try
        {
            while (String(job, "status") is not ("succeeded" or "failed" or "cancelled" or "canceled" or "expired"))
            {
                if (path is null) throw new JsonException("NaceAI accepted a document without returning a job ID.");
                await Task.Delay(TimeSpan.FromSeconds(1), deadline.Token);
                (job, _) = await SendJsonAsync(HttpMethod.Get, path, null, null, deadline.Token);
            }
            return job;
        }
        catch (OperationCanceledException)
        {
            if (path is not null) await CancelAsync(HttpMethod.Delete, path);
            if (!ct.IsCancellationRequested) throw new ProviderRequestException("NaceAI document job timed out.", 504);
            throw;
        }
    }

    private async Task<(string Name, JsonElement Source)> DocumentSourceAsync(ResponseContentPart part, int index, CancellationToken ct)
    {
        var (data, name) = part switch
        {
            InputFilePart { FileId: null } item => (item.FileUrl ?? item.FileData, item.Filename),
            InputImagePart item => (item.ImageUrl, null),
            _ => (null, null)
        };
        if (string.IsNullOrWhiteSpace(data)) throw new ProviderRequestException("NaceAI requires inline document data or an HTTPS URL.");
        var defaultName = $"document-{index + 1}";
        if (data.StartsWith("http:", StringComparison.OrdinalIgnoreCase) || data.StartsWith("https:", StringComparison.OrdinalIgnoreCase))
        {
            var url = PublicMediaDelivery.RequirePublicHttpsUri(data);
            var filename = FileName(name ?? Path.GetFileName(url.AbsolutePath), defaultName);
            return (filename, JsonSerializer.SerializeToElement(new { type = "url", url = data, file_name = filename }, Json));
        }
        if (data.Length > (UploadLimit + 2L) / 3 * 4 + 128) throw new ProviderRequestException("NaceAI inline document is too large.", 413);
        var file = data.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? EmbeddedAttachment.FromDataUrl(data, name)
            : EmbeddedAttachment.FromBase64(data, "application/octet-stream", name);
        if (file.Bytes.Length is 0 or > UploadLimit) throw new ProviderRequestException("Invalid NaceAI inline document size.", 413);
        var localName = FileName(name, defaultName);
        return (localName, await UploadAsync(localName, file.Bytes, file.MediaType, ct));
    }

    private async Task<JsonElement> UploadAsync(string name, byte[] bytes, string mediaType, CancellationToken ct)
    {
        var (grantBody, _) = await SendJsonAsync(HttpMethod.Post, "v1/documents/upload-grants",
            new { path = name, total_size_bytes = bytes.Length, ttl_seconds = 600 }, null, ct);
        var grant = Root(grantBody, "result");
        var location = String(grant, "upload_url");
        var token = String(grant, "token");
        using var client = clients.CreateClient(Uploads);
        if (!Uri.TryCreate(client.BaseAddress, location, out var target) || target.Scheme != "https"
            || target.UserInfo.Length != 0 || target.Fragment.Length != 0 || target.Authority != client.BaseAddress!.Authority
            || string.IsNullOrWhiteSpace(token) || token.Any(char.IsControl)) throw new JsonException("Invalid NaceAI upload grant.");
        using var form = new MultipartFormDataContent();
        AddFile(form, "file", new MemoryStream(bytes, writable: false), mediaType, name);
        form.Add(new StringContent(JsonSerializer.Serialize(new { path = name, total_size_bytes = bytes.Length }, Json), Encoding.UTF8, "application/json"), "metadata");
        using var upload = new HttpRequestMessage(HttpMethod.Post, target) { Content = form };
        upload.Headers.Add("X-Upload-Token", token);
        using var response = await NativeHttp.SendAsync(client, upload, ct);
        var file = Root(Root(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), "result"), "file");
        var workspace = String(file, "workspace_id") ?? String(grant, "workspace_id");
        var id = String(file, "file_id") ?? String(file, "id");
        if (string.IsNullOrWhiteSpace(workspace) || string.IsNullOrWhiteSpace(id)) throw new JsonException("NaceAI did not return a workspace file reference.");
        return JsonSerializer.SerializeToElement(new { type = "workspace_file", workspace_id = workspace, file_id = id }, Json);
    }

    private static string FileName(string? name, string fallback)
    {
        var result = new string((Path.GetFileName(name) ?? "").Where(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_').Take(120).ToArray());
        return result is "" or "." or ".." ? fallback : result;
    }

    private static JsonElement Root(JsonElement value, string name) => Property(value, name) is { ValueKind: JsonValueKind.Object } child ? child : value;

    private static string DocumentText(string operation, JsonElement job)
    {
        var result = Root(job, "result");
        if (operation == "parse")
        {
            var document = Root(result, "document");
            return String(document, "markdown") ?? String(document, "text") ?? String(result, "markdown")
                ?? (Property(document, "pages") is { ValueKind: JsonValueKind.Array } pages
                    ? string.Join("\n\n", pages.EnumerateArray().Select(page => String(page, "markdown") ?? String(page, "text")).OfType<string>())
                    : result.GetRawText());
        }
        var selected = Property(result, operation switch { "classify" => "units", "split" => "segments", "ground" => "targets", _ => "data" });
        return (selected.ValueKind == JsonValueKind.Undefined ? result : selected).GetRawText();
    }
}
