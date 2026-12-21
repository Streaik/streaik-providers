using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.VLMRun;

internal sealed partial class VLMRunProvider
{
    private const int AttachmentLimit = 25 * 1024 * 1024;
    private const int FileLimit = 16;
    private static readonly HashSet<string> AgentControls = new(StringComparer.OrdinalIgnoreCase)
        { "stream", "name", "previous_response_id", "conversation", "input", "instructions", "store", "background" };

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await foreach (var part in ExecuteAgentAsync(request, false, ct))
        {
            if (part is ResponseCompleted { Response: { } result }) return result;
            if (part is ResponseFailed { Response: { } failed }) return failed;
        }
        throw new IOException("VLMRun did not return a terminal execution.");
    }

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ExecuteAgentAsync(request, true, ct);

    private async IAsyncEnumerable<ResponseStreamPart> ExecuteAgentAsync(ResponseRequest request, bool streaming, [EnumeratorCancellation] CancellationToken ct)
    {
        if (request.Model is not { } model || !IsAgent(model) || model.Length <= "agent/".Length)
            throw new ProviderRequestException("Select a VLMRun agent model.", 422);
        if (request.PreviousResponseId is not null)
            throw new ProviderRequestException("VLMRun agent executions do not support continuation.", 422);
        if (request.Tools?.Any() == true || request.ToolChoice is not null && request.ToolChoice.ToString() is not ("auto" or "none"))
            throw new ProviderRequestException("Configure VLMRun agent tools in its native config.", 422);

        var native = NativeMediaOptions.Read(Id, request.AdditionalProperties, AgentControls, legacyMetadata: true);
        var body = JsonSerializer.SerializeToNode(native, Json)!.AsObject();
        body["name"] = model["agent/".Length..];
        body.TryAdd("batch", true);
        if (request.MaxOutputTokens is { } tokens) body.TryAdd("max_output_tokens", tokens);
        if (body["inputs"] is not (null or JsonObject)) throw new ProviderRequestException("VLMRun inputs must be an object.", 422);
        var inputs = (JsonObject?)body["inputs"] ?? new JsonObject();
        if (!ReferenceEquals(inputs, body["inputs"])) body["inputs"] = inputs;
        var latest = (request.Input?.Items ?? []).OfType<ResponseInputMessage>().LastOrDefault(m => m.Role == ResponseRole.User);
        var parts = latest?.Content.Parts ?? [];
        var text = latest?.Content.Text ?? request.Input?.Text ?? string.Join('\n', parts.OfType<InputTextPart>().Select(p => p.Text));
        var instruction = string.Join("\n\n", new[] { request.Instructions, text }.Where(s => !string.IsNullOrWhiteSpace(s)));
        if (instruction.Length != 0) inputs.TryAdd("instruction", new JsonObject { ["type"] = "text", ["text"] = instruction });
        var media = parts.Where(part => part is not InputTextPart).Select(ParseAttachment).ToArray();
        if (media.Length > FileLimit || media.Sum(file => (long)(file.Raw?.Bytes.Length ?? 0)) > AttachmentLimit)
            throw new ProviderRequestException("VLMRun attachment limit exceeded.", 413);
        if (inputs.Count == 0 && media.Length == 0 && body["config"] is not JsonObject)
            throw new ProviderRequestException("VLMRun requires an instruction, attachment, or native inputs.", 422);

        var key = ApiKey();
        using var client = CreateClient();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        var token = deadline.Token;
        var wire = new AgentResponses(model, Id);
        var ownedFiles = new HashSet<string>(StringComparer.Ordinal);
        if (streaming) yield return wire.Created();

        ResponseStreamPart terminal;
        try
        {
            var next = 0;
            foreach (var (reference, rawFile) in media)
            {
                string slot;
                do { slot = ++next == 1 ? "file" : $"file_{next}"; } while (inputs.ContainsKey(slot));
                if (rawFile is null) inputs[slot] = reference;
                else
                {
                    var fileId = await UploadAsync(client, rawFile, key, token);
                    ownedFiles.Add(fileId);
                    inputs[slot] = FileId(fileId);
                }
            }
            var raw = await NativeHttp.PostAsync<JsonObject, JsonElement>(client, "agent/execute", body, Bearer(key), EmptyHeaders, Json, token);
            var executionId = String(raw, "id");
            while (String(raw, "status") is "pending" or "enqueued" or "queued" or "running")
            {
                if (executionId is not { Length: > 0 }) throw new JsonException("VLMRun returned no execution ID.");
                if (streaming) yield return wire.InProgress(new { execution_id = executionId, raw = Safe(raw, key) });
                raw = await NativeHttp.GetAsync<JsonElement>(client, $"agent/executions/{Segment(executionId)}", Bearer(key), token);
                if (String(raw, "id") is { } polled && polled != executionId) throw new JsonException("VLMRun returned a different execution.");
                if (String(raw, "status") is "pending" or "enqueued" or "queued" or "running") await Task.Delay(TimeSpan.FromMilliseconds(500), token);
            }

            var safe = Safe(raw, key);
            var status = String(safe, "status");
            var metadata = new { execution_id = executionId, status, raw = safe };
            if (status != "completed") terminal = wire.Failed(metadata, String(safe, "error") ?? $"VLMRun did not complete the run (status: {status ?? "missing"}).");
            else
            {
                var output = Property(safe, "response");
                var result = output.ValueKind switch { JsonValueKind.String => output.GetString(), JsonValueKind.Undefined or JsonValueKind.Null => null, _ => output.GetRawText() };
                if (!string.IsNullOrEmpty(result))
                {
                    if (streaming) foreach (var part in wire.Text(result)) yield return part;
                    else wire.Add(wire.Message(result));
                }
                if (executionId is { Length: > 0 })
                    await foreach (var artifact in ArtifactsAsync(client, key, "execution_id", executionId, token, references: ArtifactIds(result)))
                    {
                        if (streaming) foreach (var part in wire.Tool(artifact)) yield return part;
                        else wire.Add(artifact);
                    }
                terminal = wire.Finished(metadata);
            }
        }
        finally { await DeleteOwnedFilesAsync(client, key, ownedFiles); }
        yield return terminal;
    }

    private static async Task<string> UploadAsync(HttpClient client, EmbeddedAttachment file, string key, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "files?purpose=assistants&generate_public_url=false") { Content = file.Multipart() };
        Bearer(key)(request.Headers);
        using var response = await NativeHttp.SendAsync(client, request, ct);
        var uploaded = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var id = String(uploaded, "id") ?? throw new JsonException("VLMRun did not return an uploaded file ID.");
        _ = Segment(id);
        return id;
    }

    private static async Task DeleteOwnedFilesAsync(HttpClient client, string key, IEnumerable<string> ids)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await Task.WhenAll(ids.Select(async id =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Delete, $"files/{Segment(id)}");
            Bearer(key)(request.Headers);
            try { using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token); }
            catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException) { }
        }));
    }

    private static (JsonObject? Reference, EmbeddedAttachment? Raw) ParseAttachment(ResponseContentPart content) => content switch
    {
        InputFilePart { FileId: { Length: > 0 } id, FileUrl: null, FileData: null } => (FileId(id), null),
        InputImagePart { FileId: { Length: > 0 } id, ImageUrl: null } => (FileId(id), null),
        InputAudioPart { FileId: { Length: > 0 } id, AudioUrl: null } => (FileId(id), null),
        InputFilePart { FileId: null, FileUrl: null, FileData: { Length: > 0 } value } file => Attachment(value, "file_url", file.Filename),
        InputFilePart { FileId: null, FileData: null, FileUrl: { Length: > 0 } value } file => Attachment(value, "file_url", file.Filename),
        InputImagePart { FileId: null, ImageUrl: { Length: > 0 } value } image => Attachment(value, "image_url", detail: image.Detail),
        InputAudioPart { FileId: null, AudioUrl: { Length: > 0 } value } => Attachment(value, "audio_url"),
        _ => throw new ProviderRequestException("VLMRun requires an inline attachment, an HTTP(S) URL, or a VLMRun file ID.", 422)
    };

    private static (JsonObject? Reference, EmbeddedAttachment? Raw) Attachment(string value, string type, string? filename = null, string? detail = null)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0)
        {
            var url = new JsonObject { ["url"] = value };
            if (detail is not null) url["detail"] = detail;
            return (new JsonObject { ["type"] = type, [type] = url }, null);
        }
        if (value.Length > AttachmentLimit * 4 / 3 + 1024) throw new ProviderRequestException("VLMRun attachment limit exceeded.", 413);
        if (value.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return (null, EmbeddedAttachment.FromDataUrl(value, filename));
        if (type != "file_url") throw new ProviderRequestException("VLMRun image or audio requires a data URL or a public URL.", 422);
        return (null, EmbeddedAttachment.FromBase64(value, null, filename));
    }

    private static JsonObject FileId(string id) => new() { ["type"] = "input_file", ["file_id"] = id };
}
