using System.Text.Json;
using Streaik.Responses;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.DevicAI;

internal sealed partial class DevicAIProvider
{
    private const int AttachmentLimit = 25 * 1024 * 1024;

    private static async Task AddAttachmentsAsync(Turn turn, IEnumerable<ResponseContentPart> parts, List<JsonElement> uploads, List<string> assets)
    {
        List<JsonElement> files = [];
        List<JsonElement> images = [];
        var remaining = AttachmentLimit;
        foreach (var part in parts)
        {
            var (data, name, image) = part switch
            {
                InputImagePart reference => (reference.ImageUrl, "image", true),
                InputFilePart reference => (reference.FileData ?? reference.FileUrl, reference.Filename ?? "attachment", false),
                InputTextPart => (null, null, false),
                _ => throw new ProviderRequestException("DevicAI assistant attachment is not supported.", 422)
            };
            if (name is null) continue;
            if (data is null) throw new ProviderRequestException("DevicAI requires inline files or HTTPS URLs rather than file IDs.");
            string url;
            string? type;
            if (data.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                // Upstream fetches caller-supplied references. The gateway does not follow them.
                url = PublicMediaDelivery.RequirePublicHttpsUri(data).AbsoluteUri;
                type = null;
            }
            else
            {
                if (data.Length > remaining * 4L / 3 + 256) throw new ProviderRequestException("DevicAI attachments exceed the upload limit.", 413);
                var file = data.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? EmbeddedAttachment.FromDataUrl(data, name)
                    : EmbeddedAttachment.FromBase64(data, null, name);
                if (file.Bytes.Length == 0 || file.Bytes.Length > remaining) throw new ProviderRequestException("DevicAI attachments exceed the upload limit or are empty.", 413);
                remaining -= file.Bytes.Length;
                using var form = new MultipartFormDataContent();
                AddFile(form, "file", new MemoryStream(file.Bytes, false), file.MediaType, file.Filename);
                var uploaded = await MediaHttp.JsonAsync<JsonElement>(turn.Client, HttpMethod.Post, "files/upload", form, "Bearer", turn.Key, turn.Headers, turn.Token);
                url = String(uploaded, "downloadUrl") ?? throw new JsonException("DevicAI did not return a downloadUrl.");
                _ = PublicMediaDelivery.RequirePublicHttpsUri(url);
                name = String(uploaded, "name") ?? file.Filename;
                type = String(uploaded, "fileType");
                image |= file.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) || type == "image";
                uploads.Add(turn.Safe(uploaded, url));
            }
            assets.Add(url);
            if (image) images.Add(Element(new { imageUrl = url }));
            else files.Add(Element(new { name, donwloadUrl = url, fileType = type ?? (name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ? "pdf" : "other") }));
        }
        if (files.Count > 0) Append("files", files);
        if (images.Count > 0) Append("images", images);

        void Append(string field, List<JsonElement> generated)
        {
            if (turn.Body.TryGetValue(field, out var native))
            {
                if (native.ValueKind != JsonValueKind.Array) throw new ProviderRequestException($"DevicAI {field} must be an array.");
                generated.InsertRange(0, native.EnumerateArray());
            }
            NativeMediaOptions.Set(turn.Body, field, generated);
        }
    }

    public bool IsSpeechModel(string model) => false;
    public bool IsTranscriptionModel(string model) => model.Equals("whisper", StringComparison.OrdinalIgnoreCase);

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("DevicAI transcription supports whisper.", 422);
        var native = NativeMediaOptions.Read(Id, options, Set("model", "file", "audio", "stream", "response_format"));
        Aliases(native, ("chatUid", "chat_uid"), ("messageUid", "message_uid"), ("tenantId", "tenant_id"));
        if (language is { Length: > 0 }) NativeMediaOptions.Set(native, "language", language);
        using var client = clients.CreateClient(Id);
        using var form = new MultipartFormDataContent();
        AddFile(form, "audio", audio, mediaType, fileName);
        foreach (var (field, value) in native)
            if (value.ValueKind != JsonValueKind.Null)
                form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), field);
        var key = RequiredKey(credentials, Id);
        using var upstream = await MediaHttp.SendAsync(client, HttpMethod.Post, "whisper", form, "Bearer", key, headers, ct);
        var raw = NativeMediaOptions.SafeResult(await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct), key);
        return new() { Text = String(raw, "text") ?? throw new JsonException("DevicAI returned no transcript."),
            Language = String(raw, "language") ?? language, ProviderMetadata = NativeMediaOptions.Metadata(Id, raw),
            Response = new() { ModelId = model, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(upstream), Body = raw } };
    }
}
