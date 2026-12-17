using System.Security.Cryptography;
using System.Text.Json;
using Streaik.Responses;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.OpenAI;

public sealed partial class OpenAIProvider
{
    internal sealed record VideoUpload(string Sha256, InputVideoReferencePart Reference);

    private static bool IsInlineVideo(string? value) => value?.StartsWith("data:video/", StringComparison.OrdinalIgnoreCase) == true;

    internal static string? VideoReadExecution(ResponseRequest request)
    {
        if (request.AdditionalProperties?.ContainsKey("tools") == true) return null;
        var definitions = request.Tools?.Where(tool => tool.Type == "video_read").ToArray();
        if (definitions is not { Length: 1 }) return null;
        var execution = definitions[0].Extra?.GetValueOrDefault("execution");
        return execution is { ValueKind: JsonValueKind.String } mode ? mode.GetString() : null;
    }

    internal async Task<IReadOnlyList<VideoUpload>> StageVideoReadAttachmentsAsync(ResponseRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var execution = VideoReadExecution(request);
        if (execution is not ("server" or "client")) return [];
        var attachments = UserMessages(request).SelectMany(message => (message.Content.Parts ?? [])
            .Select((part, index) => (message, part, index)))
            .Where(entry => entry.part is InputFilePart { FileId: null, FileUrl: null } file && IsInlineVideo(file.FileData))
            .ToArray();
        if (attachments.Length == 0) return [];
        if (execution == "client") throw new ProviderRequestException("Client video reads require local video references, not inline video files.", 422);

        var key = RequireKey();
        using var client = clients.CreateClient(Id);
        var uploaded = new Dictionary<string, VideoUpload>(StringComparer.Ordinal);
        foreach (var group in attachments.GroupBy(entry => entry.message))
        {
            var parts = group.Key.Content.Parts!.ToList();
            foreach (var (_, part, index) in group)
            {
                ct.ThrowIfCancellationRequested();
                var file = (InputFilePart)part;
                var attachment = EmbeddedAttachment.FromDataUrl(file.FileData!, file.Filename);
                var hash = Convert.ToHexStringLower(SHA256.HashData(attachment.Bytes));
                if (!uploaded.TryGetValue(hash, out var result))
                {
                    var form = attachment.Multipart();
                    form.Add(new StringContent("user_data"), "purpose");
                    using var upload = new HttpRequestMessage(HttpMethod.Post, "v1/files") { Content = form };
                    Authenticate(upload.Headers, key);
                    NativeHttp.ApplyHeaders(upload, headers);
                    using var response = await NativeHttp.SendAsync(client, upload, ct);
                    var data = await NativeHttp.ReadAsync<JsonElement>(response, JsonSerializerOptions.Web, ct);
                    var id = String(data, "id");
                    if (id is not { Length: > 5 and <= 256 } || !id.StartsWith("file-", StringComparison.Ordinal)
                        || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                        throw new HttpRequestException("OpenAI did not return a valid video file ID.");
                    result = new VideoUpload(hash, new InputVideoReferencePart { Execution = "server", FileId = id });
                    uploaded.Add(hash, result);
                }
                parts[index] = result.Reference;
            }
            group.Key.Content = new ResponseMessageContent(parts);
        }
        return uploaded.Values.ToArray();
    }
}
