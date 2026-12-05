using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Streaik.Messages;

namespace Streaik.Providers.Anthropic;

public sealed partial class AnthropicProvider
{
    internal const string CodeExecutionName = "code_execution";

    internal static bool IsCodeExecutionTool(JsonElement tool) => tool.ValueKind == JsonValueKind.Object
        && tool.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
        && tool.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
        && IsCodeExecutionTool(type.GetString(), name.GetString());

    private static bool IsCodeExecutionTool(string? type, string? name) => name == CodeExecutionName
        && type is { Length: 23 } && type.StartsWith("code_execution_", StringComparison.Ordinal)
        && type[15..].All(char.IsAsciiDigit);

    private static bool CodeExecutionAllowed(MessagesRequest request)
    {
        if (request.AdditionalProperties?.ContainsKey("tool_choice") == true
            || request.ToolChoice is { } choice && !(choice.Type is "auto" or "any" || choice is { Type: "tool", Name: CodeExecutionName }))
            return false;
        if (request.AdditionalProperties?.TryGetValue("tools", out var raw) == true)
            return request.Tools is null && raw.ValueKind == JsonValueKind.Array && raw.EnumerateArray().Any(IsCodeExecutionTool);
        return request.Tools?.Any(tool => IsCodeExecutionTool(tool.Type, tool.Name)) == true;
    }

    private static async Task<IReadOnlyDictionary<string, string>> PrepareCodeExecutionAttachmentsAsync(MessagesRequest request,
        HttpClient client, Action<HttpRequestHeaders> auth, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!CodeExecutionAllowed(request)) return headers;
        var latest = request.Messages.LastOrDefault(message => message.Role == "user");
        var uploads = new List<(List<MessageContentBlock> Blocks, int Index, EmbeddedAttachment File)>();
        var replacements = new List<(MessageParam Message, List<MessageContentBlock> Blocks)>();
        var needsFilesBeta = false;
        foreach (var message in request.Messages)
        {
            if (message.Role != "user" || message.Content.Blocks is not { } blocks) continue;
            List<MessageContentBlock>? replacement = null;
            for (var i = 0; i < blocks.Count; i++)
            {
                var block = blocks[i];
                if (block.Type == "container_upload") needsFilesBeta = true;
                if (block.Type is not ("document" or "image")
                    || block.Source is not { Type: "base64" or "text", Data: { } data } source) continue;
                ct.ThrowIfCancellationRequested();
                replacement ??= [.. blocks];
                if (!ReferenceEquals(message, latest))
                {
                    replacement[i] = new MessageContentBlock { Type = "text", Text = EmbeddedAttachment.HistoryText(block.Title), CacheControl = block.CacheControl };
                    continue;
                }
                var file = source.Type == "base64" ? EmbeddedAttachment.FromBase64(data, source.MediaType, block.Title)
                    : EmbeddedAttachment.Create(Encoding.UTF8.GetBytes(data), source.MediaType ?? "text/plain", block.Title);
                uploads.Add((replacement, i, file));
            }
            if (replacement is not null) replacements.Add((message, replacement));
        }

        foreach (var (blocks, index, file) in uploads)
        {
            using var upload = new HttpRequestMessage(HttpMethod.Post, "v1/files") { Content = file.Multipart() };
            auth(upload.Headers);
            upload.Headers.Add("anthropic-beta", FilesApiBeta);
            NativeHttp.ApplyHeaders(upload, headers);
            using var response = await NativeHttp.SendAsync(client, upload, ct);
            var result = await NativeHttp.ReadAsync<JsonElement>(response, JsonSerializerOptions.Web, ct);
            var fileId = result.ValueKind == JsonValueKind.Object && result.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
                ? id.GetString() : null;
            if (!IsGeneratedFileId(fileId)) throw new HttpRequestException("Anthropic did not return a valid attachment ID.");
            blocks[index] = new MessageContentBlock { Type = "container_upload", FileId = fileId, CacheControl = blocks[index].CacheControl };
            needsFilesBeta = true;
        }

        foreach (var (message, blocks) in replacements) message.Content = new MessagesContent(blocks);
        if (!needsFilesBeta) return headers;
        const string beta = "anthropic-beta";
        var combined = new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase);
        var existing = combined.GetValueOrDefault(beta);
        if (existing?.Split(',', StringSplitOptions.TrimEntries).Contains(FilesApiBeta, StringComparer.OrdinalIgnoreCase) != true)
            combined[beta] = string.IsNullOrWhiteSpace(existing) ? FilesApiBeta : $"{existing},{FilesApiBeta}";
        return combined;
    }
}
