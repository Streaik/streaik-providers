using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class CloudFerroProviderRegistration
{
    public static IServiceCollection AddCloudFerro(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, CloudFerroProvider.Id, "https://api-sherlock.cloudferro.com/");
        return services.AddProvider<CloudFerroProvider>(CloudFerroProvider.Id);
    }
}

internal sealed class CloudFerroProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, "openai/v1/")
{
    internal const string Id = "cloudferro";
    private const string OcrModel = "olmOCR-7B-0225-preview";
    private const int InlineLimit = 25 * 1024 * 1024;
    private const int MarkdownLimit = 4 * 1024 * 1024;
    private static readonly (string Id, string Name, string Owner, string Type)[] KnownModels =
    [
        (OcrModel, "olmOCR 7B 0225 Preview", Id, "language"),
        ("BAAI/bge-multilingual-gemma2", "BGE Multilingual Gemma2", "BAAI", "embedding"),
        ("intfloat/e5-mistral-7b-instruct", "E5 Mistral 7B Instruct", "intfloat", "embedding"),
        ("dunzhang/stella_en_1.5B_v5", "Stella EN 1.5B v5", "dunzhang", "embedding")
    ];

    internal static bool IsOcrModel(string model) => model == OcrModel;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (!seen.Add(model.Id)) continue;
            var known = KnownModels.FirstOrDefault(entry => entry.Id == model.Id);
            model.Type = known.Type ?? (model.Type == "model" ? "language" : model.Type);
            if (known.Id is not null && model.Name == model.Id) model.Name = known.Name;
            yield return model;
        }
        foreach (var (id, name, owner, type) in KnownModels)
            if (seen.Add(id)) yield return new() { Id = id, Name = name, Type = type, OwnedBy = owner };
    }

    public override Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => IsOcrModel(request.Model) ? RecognizeAsync(request, headers, ct) : base.CompleteChatAsync(request, headers, ct);

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (!IsOcrModel(request.Model))
        {
            await foreach (var chunk in base.StreamChatAsync(request, headers, ct)) yield return chunk;
            yield break;
        }

        var result = await RecognizeAsync(request, headers, ct);
        yield return new() { Id = result.Id, Model = result.Model, Created = result.Created, AdditionalProperties = result.AdditionalProperties,
            Choices = [new() { Index = 0, FinishReason = "stop", Delta = new() { Role = "assistant", Content = result.Choices.Single().Message.Content } }] };
    }

    private async Task<ChatCompletion> RecognizeAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Tools?.Any() == true) throw new ProviderRequestException("CloudFerro OCR does not support tools.", 422);
        var latest = request.Messages.LastOrDefault(message => message.Role == "user");
        var parts = (latest?.Content.Parts ?? []).Where(part => part is ChatMessageFilePart or ChatMessageImagePart).ToArray();
        if (parts.Length == 0) throw new ProviderRequestException("CloudFerro OCR requires an inline file in the latest user message.", 422);

        var files = new List<EmbeddedAttachment>();
        var remaining = InlineLimit;
        foreach (var part in parts)
        {
            var file = InlineFile(part, remaining);
            remaining -= file.Bytes.Length;
            files.Add(file);
        }

        var markdown = new List<string>();
        var metadata = new List<object>();
        var total = 0;
        using var client = CreateClient();
        foreach (var file in files)
        {
            using var upload = new HttpRequestMessage(HttpMethod.Post, "vision/v1/ocr/" + OcrModel) { Content = file.Multipart() };
            ChatAuth()(upload.Headers);
            upload.Headers.Accept.ParseAdd("text/markdown");
            NativeHttp.ApplyHeaders(upload, headers);
            using var response = await NativeHttp.SendAsync(client, upload, ct);
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var buffer = new char[8192];
            var text = new StringBuilder();
            while (await reader.ReadAsync(buffer.AsMemory(), ct) is > 0 and var count)
            {
                total += count;
                if (total > MarkdownLimit) throw new IOException("CloudFerro OCR output is too large.");
                text.Append(buffer, 0, count);
            }
            markdown.Add(text.ToString());
            metadata.Add(new { filename = file.Filename, mediaType = file.MediaType, fileIndex = metadata.Count,
                headers = NativeHttp.SafeResponseMetadataHeaders(response) });
        }

        return new() { Id = $"chatcmpl_{Guid.NewGuid():N}", Model = request.Model, Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Choices = [new() { Index = 0, FinishReason = "stop", Message = new() { Role = "assistant", Content = string.Join("\n\n", markdown) } }],
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(NativeMediaOptions.Metadata(Id,
                new { fileCount = files.Count, files = metadata }), Json) } };
    }

    private static EmbeddedAttachment InlineFile(ChatMessageContentPart part, int remaining)
    {
        var (data, name) = part switch
        {
            ChatMessageFilePart { File: { FileId: null, FileData: { } value } file } => (value.Trim(), file.Filename),
            ChatMessageImagePart { ImageUrl.Url: { } value } => (value.Trim(), null),
            _ => throw new ProviderRequestException("CloudFerro OCR requires inline base64 files, not links or file IDs.", 422)
        };
        if (data.Length > ((remaining + 2) / 3) * 4 + 256)
            throw new ProviderRequestException("CloudFerro OCR files exceed the inline size limit.", 413);
        var fileData = data.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? EmbeddedAttachment.FromDataUrl(data, name)
            : EmbeddedAttachment.FromBase64(data, "application/octet-stream", name);
        if (fileData.Bytes.Length > remaining) throw new ProviderRequestException("CloudFerro OCR files exceed the inline size limit.", 413);
        return fileData;
    }
}
