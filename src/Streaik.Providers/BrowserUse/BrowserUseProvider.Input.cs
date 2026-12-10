using System.Net.Http.Headers;
using System.Text.Json;
using Streaik.Responses;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class BrowserUseProvider
{
    private const int MaxFileBytes = 50 * 1024 * 1024;
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
        { "task", "model", "stream", "input", "X-Browser-Use-API-Key", "x-browseruse-key", "receipt" };

    private (Dictionary<string, JsonElement> Body, List<EmbeddedAttachment> Files, Guid? Workspace, BrowserUseSession? Session) Prepare(ResponseRequest request)
    {
        var choice = request.ToolChoice is JsonElement { ValueKind: JsonValueKind.String } value ? value.GetString() : request.ToolChoice as string;
        if (request.Tools?.Any() == true || request.ToolChoice is not null && choice is not ("none" or "auto"))
            throw new ProviderRequestException("Browser Use executes its own tools, not client tools.", 422);
        if (request.PreviousResponseId is not null || request.Conversation is not null)
            throw new ProviderRequestException("Continue Browser Use by replaying the browseruse_session tool result.", 422);

        var items = request.Input?.Items;
        var turn = items?.LastOrDefault() as ResponseInputMessage;
        if (items is not null && turn?.Role != ResponseRole.User)
            throw new ProviderRequestException("Browser Use requires a new user turn.", 422);
        var instructions = new List<string>();
        if (!string.IsNullOrWhiteSpace(request.Instructions)) instructions.Add(request.Instructions);
        if (items is not null)
            foreach (var message in items.OfType<ResponseInputMessage>().Where(item => item.Role is ResponseRole.System or ResponseRole.Developer))
            {
                if (message.Content.Parts?.Any(part => part is not InputTextPart) == true)
                    throw new ProviderRequestException("Browser Use instructions must be text.", 422);
                if (message.Content.Text is { Length: > 0 } text) instructions.Add(text);
                else instructions.AddRange((message.Content.Parts ?? []).OfType<InputTextPart>().Select(part => part.Text));
            }
        var texts = new List<string>();
        var files = new List<EmbeddedAttachment>();
        if ((turn?.Content.Text ?? request.Input?.Text) is { } input) texts.Add(input);
        foreach (var part in turn?.Content.Parts ?? [])
        {
            switch (part)
            {
                case InputTextPart text: texts.Add(text.Text); break;
                case InputFilePart { FileData: { Length: > 0 } data, FileId: null, FileUrl: null } file:
                    AddFile(data, file.Filename, data.StartsWith("data:", StringComparison.OrdinalIgnoreCase)); break;
                case InputImagePart { ImageUrl: { Length: > 0 } url, FileId: null } when url.StartsWith("data:", StringComparison.OrdinalIgnoreCase):
                    AddFile(url, null, true); break;
                default: throw new ProviderRequestException("Browser Use accepts text and inline base64 attachments. Use attachedFileIds for existing workspace uploads.", 422);
            }
        }
        if (!texts.Any(text => !string.IsNullOrWhiteSpace(text)) && files.Count == 0 && instructions.Count == 0)
            throw new ProviderRequestException("Browser Use requires a non-empty task.", 422);
        if (texts.Count == 0 && files.Count != 0) texts.Add("Use the attached files.");
        var task = string.Join("\n\n", instructions.Concat(texts));

        var options = ReadNativeOptions(request.AdditionalProperties);
        var session = Replay(items);
        if (options.Keys.Any(name => name.Replace("_", "", StringComparison.Ordinal).Equals("sessionId", StringComparison.OrdinalIgnoreCase)))
            throw new ProviderRequestException("Browser Use sessionId is set by replaying the protected session receipt.", 422);
        var workspace = ReadId(JsonSerializer.SerializeToElement(options, Json), "workspaceId");
        if (options.TryGetValue("workspaceId", out var workspaceValue) && workspaceValue.ValueKind != JsonValueKind.Null && workspace is null)
            throw new ProviderRequestException("Browser Use workspaceId must be a UUID.", 422);
        if (session is not null && workspace is not null && workspace != session.WorkspaceId)
            throw new ProviderRequestException("A Browser Use continuation cannot switch workspaces.", 422);
        if (session is not null) NativeMediaOptions.Set(options, "sessionId", session.SessionId);
        NativeMediaOptions.Set(options, "task", task);
        if (request.Model is { Length: > 0 } model && model != DefaultModel) NativeMediaOptions.Set(options, "model", model);
        return (options, files, workspace ?? session?.WorkspaceId, session);

        void AddFile(string data, string? name, bool dataUrl)
        {
            if (files.Count >= 10 || data.Length > (MaxFileBytes + 2L) / 3 * 4 + 256)
                throw new ProviderRequestException("Browser Use accepts up to 10 attachments, at most 50 MiB total.", 422);
            var file = dataUrl ? EmbeddedAttachment.FromDataUrl(data, name) : EmbeddedAttachment.FromBase64(data, null, name);
            if (files.Sum(item => (long)item.Bytes.Length) + file.Bytes.Length > MaxFileBytes)
                throw new ProviderRequestException("Browser Use attachments exceed 50 MiB total.", 422);
            files.Add(file);
        }
    }

    private static Dictionary<string, JsonElement> ReadNativeOptions(Dictionary<string, JsonElement>? extras)
    {
        if (extras?.TryGetValue("providerMetadata", out var metadata) == true)
        {
            if (metadata.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("providerMetadata must be an object.", 422);
            if (metadata.TryGetProperty(Id, out var scoped) && !extras.ContainsKey(Id))
                extras = new(extras) { [Id] = scoped };
        }
        return NativeMediaOptions.Read(Id, extras, Reserved);
    }

    private BrowserUseSession? Replay(IEnumerable<ResponseInputItem>? items)
    {
        foreach (var item in (items ?? []).Reverse())
        {
            string? itemId;
            JsonElement output;
            if (item is ResponseMcpCallItem { ServerLabel: Id, Name: SessionTool, Id: { } id, Status: "completed", Output: { } result }
                && id.StartsWith(ReceiptPrefix, StringComparison.Ordinal)) (itemId, output) = (id, result);
            else if (item is ResponseFunctionCallOutputItem { CallId: { } callId } reply && callId.StartsWith(ReceiptPrefix, StringComparison.Ordinal))
                (itemId, output) = (callId, Property(JsonSerializer.SerializeToElement<ResponseInputItem>(reply, ResponseJson.Default), "output"));
            else continue;

            if (output.ValueKind == JsonValueKind.String)
            {
                try { output = JsonSerializer.Deserialize<JsonElement>(output.GetString()!); }
                catch (JsonException) { throw InvalidReceipt(); }
            }
            // A deployment without a reference protector may show session details, but never trusts them for continuation.
            if (receipts is null || String(output, "receipt") is not { Length: > 0 } token) throw InvalidReceipt();
            var session = receipts.Read(token);
            if (session.ItemId != itemId || session.SessionId != ReadId(output, "sessionId") || session.WorkspaceId != ReadId(output, "workspaceId"))
                throw InvalidReceipt();
            return session;
        }
        return null;
    }

    private static ProviderRequestException InvalidReceipt() => new("Invalid or unavailable Browser Use session receipt.", 403);

    private async Task StageFilesAsync(HttpClient client, string key, Dictionary<string, JsonElement> body,
        List<EmbeddedAttachment> files, Guid? workspace, CancellationToken ct)
    {
        if (body.ContainsKey("sessionId") && workspace is null)
            throw new ProviderRequestException("This Browser Use session has no upload workspace.", 422);
        var prior = body.GetValueOrDefault("attachedFileIds");
        var attached = new HashSet<Guid>();
        if (prior.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in prior.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String && Guid.TryParseExact(item.GetString(), "D", out var id) && id != Guid.Empty) attached.Add(id);
                else throw new ProviderRequestException("Browser Use attachedFileIds must contain UUIDs.", 422);
        }
        else if (prior.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            throw new ProviderRequestException("Browser Use attachedFileIds must be an array.", 422);
        if (files.Count + attached.Count > 20)
            throw new ProviderRequestException("Browser Use accepts at most 20 attachment IDs per run.", 422);

        workspace ??= ReadId(await SendAsync(client, key, HttpMethod.Post, "workspaces", ct, new { }), "id")
            ?? throw new JsonException("Browser Use did not return a workspace ID.");
        // Prefix each attachment so follow-ups cannot overwrite existing workspace files.
        var names = files.Select(file => $"{Guid.NewGuid():N}-{file.Filename}").ToArray();
        var reservation = await SendAsync(client, key, HttpMethod.Post, $"workspaces/{workspace:D}/files/upload", ct, new
        {
            allowOverrides = false,
            files = files.Select((file, i) => new { name = names[i], contentType = file.MediaType, size = file.Bytes.Length }).ToArray()
        });
        var targets = Array(Property(reservation, "files")).ToArray();
        if (targets.Length != files.Count) throw new JsonException("Browser Use returned an incomplete upload reservation.");
        var byName = targets.Where(target => String(target, "name") is not null).ToLookup(target => String(target, "name"), StringComparer.Ordinal);
        using var uploadClient = clients.CreateClient(UploadClient);
        for (var i = 0; i < files.Count; i++)
        {
            if (byName[names[i]].ToArray() is not [{ } target] || ReadId(target, "id") is not { } uploadId
                || !TryHttps(String(target, "uploadUrl"), out var url)) throw new JsonException("Invalid Browser Use upload reservation.");
            using var put = new HttpRequestMessage(HttpMethod.Put, url) { Content = new ByteArrayContent(files[i].Bytes) };
            put.Content.Headers.ContentType = new MediaTypeHeaderValue(files[i].MediaType);
            put.Content.Headers.ContentLength = files[i].Bytes.Length;
            using var result = await uploadClient.SendAsync(put, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!result.IsSuccessStatusCode) throw new HttpRequestException("Browser Use workspace upload failed.", null, result.StatusCode);
            attached.Add(uploadId);
        }
        NativeMediaOptions.Set(body, "workspaceId", workspace.Value);
        NativeMediaOptions.Set(body, "attachedFileIds", attached.ToArray());
    }

    private static bool TryHttps(string? value, out Uri? uri)
        => Uri.TryCreate(value, UriKind.Absolute, out uri) && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0;
}
