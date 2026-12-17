using System.Net.Http.Headers;
using System.Text.Json;
using Streaik.Responses;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.OpenAI;

public sealed partial class OpenAIProvider
{
    private const string NativeAttachmentsKey = "openai.native_attachments";
    private const string LatestUserMessageKey = "openai.latest_user_message";

    internal static void KeepNativeAttachments(ResponseRequest request, IReadOnlySet<ResponseContentPart> attachments) =>
        (request.ExecutionMetadata ??= [])[NativeAttachmentsKey] = attachments;

    internal static void SetLatestUserMessage(ResponseRequest request, ResponseInputMessage? message) =>
        (request.ExecutionMetadata ??= [])[LatestUserMessageKey] = message;

    internal static bool HasInterpreterAttachments(ResponseRequest request) => InterpreterAttachmentsAllowed(request)
        && LatestUserMessage(request)?.Content.Parts?.Any(part => EmbeddedUrl(request, part) is not null) == true;

    private static bool InterpreterAttachmentsAllowed(ResponseRequest request) =>
        request.AdditionalProperties?.ContainsKey("tools") != true
        && request.AdditionalProperties?.ContainsKey("tool_choice") != true && InterpreterAllowed(request.ToolChoice);

    private static bool InterpreterAllowed(object? choice)
    {
        if (choice is null) return true;
        if (choice is string name) return name is "auto" or "required";
        var value = choice is JsonElement json ? json : JsonSerializer.SerializeToElement(choice, ResponseJson.Default);
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return true;
        if (value.ValueKind == JsonValueKind.String) return value.GetString() is "auto" or "required";
        return String(value, "type") == "code_interpreter"
            || String(value, "type") == "allowed_tools" && Property(value, "tools") is { ValueKind: JsonValueKind.Array } tools
                && tools.EnumerateArray().Any(tool => String(tool, "type") == "code_interpreter");
    }

    private static IEnumerable<ResponseInputMessage> UserMessages(ResponseRequest request) =>
        (request.Input?.Items ?? []).OfType<ResponseInputMessage>().Where(message => message.Role == ResponseRole.User);

    private static ResponseInputMessage? LatestUserMessage(ResponseRequest request) =>
        request.ExecutionMetadata?.TryGetValue(LatestUserMessageKey, out var message) == true
            ? message as ResponseInputMessage : UserMessages(request).LastOrDefault();

    private static string? EmbeddedUrl(ResponseRequest request, ResponseContentPart part)
    {
        if (request.ExecutionMetadata?.GetValueOrDefault(NativeAttachmentsKey) is IReadOnlySet<ResponseContentPart> native && native.Contains(part))
            return null;
        var value = part switch
        {
            InputFilePart { FileId: null, FileUrl: null } file => file.FileData,
            InputImagePart { FileId: null } image => image.ImageUrl,
            _ => null
        };
        return value?.StartsWith("data:", StringComparison.OrdinalIgnoreCase) == true && !IsInlineVideo(value) ? value : null;
    }

    private static async Task PrepareInterpreterAttachmentsAsync(ResponseRequest request, HttpClient client,
        Action<HttpRequestHeaders> auth, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Tools is null || !InterpreterAttachmentsAllowed(request)) return;
        var tools = request.Tools.Where(tool => tool.Type == "code_interpreter").ToArray();
        if (tools.Length == 0) return;

        // Older attachments may already exist in a reused container. Keep their names in
        // history, but don't upload them again or send unsupported inline files to Responses.
        var latest = LatestUserMessage(request);
        var uploads = new List<(List<ResponseContentPart> Parts, int Index, EmbeddedAttachment File)>();
        var replacements = new List<(ResponseInputMessage Message, List<ResponseContentPart> Parts)>();
        foreach (var message in UserMessages(request))
        {
            if (message.Content.Parts is not { } parts) continue;
            List<ResponseContentPart>? replacement = null;
            for (var i = 0; i < parts.Count; i++)
                if (EmbeddedUrl(request, parts[i]) is { } url)
                {
                    ct.ThrowIfCancellationRequested();
                    replacement ??= [.. parts];
                    var filename = (parts[i] as InputFilePart)?.Filename;
                    if (ReferenceEquals(message, latest))
                        uploads.Add((replacement, i, EmbeddedAttachment.FromDataUrl(url, filename)));
                    else replacement[i] = new InputTextPart(EmbeddedAttachment.HistoryText(filename));
                }
            if (replacement is not null) replacements.Add((message, replacement));
        }
        if (uploads.Count > 0)
        {
            if (tools.Length != 1) throw new ProviderRequestException("Select one OpenAI Code Interpreter container for attachments.", 422);
            await StageInterpreterAttachmentsAsync(tools[0], uploads, client, auth, headers, ct);
        }

        // Commit only after all files are staged. Internal hosted-tool rounds reuse these items.
        foreach (var (message, parts) in replacements) message.Content = new ResponseMessageContent(parts);
    }

    private static async Task StageInterpreterAttachmentsAsync(ResponseToolDefinition tool,
        IReadOnlyList<(List<ResponseContentPart> Parts, int Index, EmbeddedAttachment File)> uploads,
        HttpClient client, Action<HttpRequestHeaders> auth, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var container = tool.Extra?.GetValueOrDefault("container") ?? default;
        string? containerId;
        if (container.ValueKind == JsonValueKind.String)
        {
            containerId = container.GetString();
            if (!IsContainerId(containerId)) throw new ProviderRequestException("Invalid OpenAI Code Interpreter container ID.", 422);
        }
        else if (container.ValueKind == JsonValueKind.Undefined || String(container, "type") == "auto")
        {
            var options = container.ValueKind == JsonValueKind.Object
                ? container.EnumerateObject().Where(property => property.Name != "type").ToDictionary(p => p.Name, p => p.Value)
                : new Dictionary<string, JsonElement>();
            options.TryAdd("name", JsonSerializer.SerializeToElement("Streaik attachments"));
            var created = await NativeHttp.PostAsync<Dictionary<string, JsonElement>, JsonElement>(client, "v1/containers", options,
                auth, headers, JsonSerializerOptions.Web, ct);
            containerId = String(created, "id");
            if (!IsContainerId(containerId)) throw new HttpRequestException("OpenAI did not return a valid container ID.");
        }
        else throw new ProviderRequestException("Select an automatic or existing OpenAI Code Interpreter container for attachments.", 422);

        var endpoint = $"v1/containers/{Uri.EscapeDataString(containerId!)}/files";
        foreach (var (parts, index, file) in uploads)
        {
            // Avoid replacing a same-named file when the caller reuses a container.
            using var upload = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = file.Multipart($"{Guid.NewGuid():N}-{file.Filename}") };
            auth(upload.Headers);
            NativeHttp.ApplyHeaders(upload, headers);
            using var response = await NativeHttp.SendAsync(client, upload, ct);
            var result = await NativeHttp.ReadAsync<JsonElement>(response, JsonSerializerOptions.Web, ct);
            var path = String(result, "path");
            if (path is null || !path.StartsWith("/mnt/data/", StringComparison.Ordinal) || path.Any(char.IsControl))
                throw new HttpRequestException("OpenAI did not return a valid attachment path.");
            parts[index] = new InputTextPart($"Attachment in the Code Interpreter container: {JsonSerializer.Serialize(path, JsonSerializerOptions.Web)}");
        }

        (tool.Extra ??= [])["container"] = JsonSerializer.SerializeToElement(containerId);
    }

    private static bool IsContainerId(string? id) => id is { Length: > 5 and <= 160 } && id.StartsWith("cntr_", StringComparison.Ordinal)
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
}
