using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.DocsRouter;

public static class DocsRouterProviderRegistration
{
    public static IServiceCollection AddDocsRouter(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, DocsRouterProvider.Id, "https://api.docsrouter.com/v1/");
        return services.AddProvider<DocsRouterProvider>(DocsRouterProvider.Id);
    }
}

internal sealed class DocsRouterProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "docsrouter";
    private static readonly string[] OcrModels = ["ocr", "quality", "accuracy", "speed", "cost", "balanced"];

    internal static bool IsOcrModel(string model) => OcrModels.Contains(model.Trim(), StringComparer.OrdinalIgnoreCase);
    protected override bool HasPublicCatalog => true;

    protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.GetAsync<JsonElement>(client, "models", static _ => { }, ct);
    }

    protected override ModelPricing? Pricing(JsonElement model)
    {
        var pricing = Property(model, "pricing");
        return ProviderPrices.ReadPair(pricing, "prompt", "completion") ?? ProviderPrices.ReadPair(pricing, "input", "output");
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (!seen.Add(model.Id)) continue;
            model.Type = "language";
            yield return model;
        }
        foreach (var alias in OcrModels)
            if (seen.Add(alias)) yield return new() { Id = alias, Name = alias, Type = "language", OwnedBy = Id,
                Description = $"DocsRouter native OCR using the {(alias == "ocr" ? "balanced" : alias)} strategy and Markdown output." };
    }

    public override Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => IsOcrModel(request.Model) ? RecognizeAsync(request, headers, ct) : base.CompleteChatAsync(request, headers, ct);

    // DocsRouter completes work before it can return text. Frame the completed result for streaming clients.
    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        request.Stream = false;
        request.StreamOptions = null;
        var result = await CompleteChatAsync(request, headers, ct);
        var chunks = result.Choices.Select(choice =>
        {
            var message = choice.Message;
            return new ChatCompletionStreamChoice { Index = choice.Index, FinishReason = choice.FinishReason, Logprobs = choice.Logprobs,
                AdditionalProperties = choice.AdditionalProperties, Delta = new() { Role = message.Role, Content = message.Content,
                    Refusal = message.Refusal, AdditionalProperties = message.AdditionalProperties,
                    ToolCalls = message.ToolCalls?.OfType<ChatCompletionMessageToolCall>().Select((tool, index) => new ChatCompletionToolCallChunk
                    { Index = index, Id = tool.Id, Type = tool.Type, Function = new() { Name = tool.Function.Name, Arguments = tool.Function.Arguments } }) } };
        }).ToArray();
        var fields = result.AdditionalProperties is null ? new Dictionary<string, JsonElement>() : new(result.AdditionalProperties);
        if (result.Metadata is not null || result.MetadataExtensions is not null)
            fields["metadata"] = JsonSerializer.SerializeToElement(result, Json).GetProperty("metadata");
        yield return new() { Id = result.Id, Created = result.Created, Model = result.Model, Choices = chunks, Usage = result.Usage,
            SystemFingerprint = result.SystemFingerprint, ServiceTier = result.ServiceTier, AdditionalProperties = fields };
    }

    private async Task<ChatCompletion> RecognizeAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var strategy = request.Model.Trim().ToLowerInvariant();
        if (strategy == "ocr") strategy = "balanced";
        var latest = request.Messages.LastOrDefault(message => message.Role == "user");
        var files = (latest?.Content.Parts ?? []).Where(part => part is ChatMessageFilePart or ChatMessageImagePart).Select(FileInput).ToArray();
        if (files.Length == 0) throw new ProviderRequestException("DocsRouter OCR requires a file in the latest user message.", 422);
        if (request.Tools?.Any() == true) throw new ProviderRequestException("DocsRouter OCR does not support tools.", 422);

        var native = NativeOptionsPayload.Build(request, Id, Json, stream: false);
        var supplied = native.GetValueOrDefault("options");
        if (supplied.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Object))
            throw new ProviderRequestException("DocsRouter OCR options must be an object.");
        var options = supplied.ValueKind == JsonValueKind.Object ? supplied.EnumerateObject().ToDictionary(p => p.Name, p => p.Value) : new();
        NativeMediaOptions.Set(options, "output_format", "markdown");

        var key = ApiKey();
        using var client = CreateClient();
        var results = new List<object>();
        var texts = new List<string>();
        var usage = new Dictionary<string, decimal>();
        foreach (var (value, filename, remote, mediaType) in files)
        {
            var body = remote ? (object)new { url = value, strategy, options } : new { base64 = value, mime_type = mediaType, strategy, options };
            var raw = await NativeHttp.PostAsync<object, JsonElement>(client, "ocr", body, Bearer(key), headers, Json, ct);
            texts.Add(String(Property(raw, "result"), "text") ?? "");
            if (Property(raw, "usage") is { ValueKind: JsonValueKind.Object } counters)
                foreach (var field in counters.EnumerateObject())
                    if (field.Value.ValueKind == JsonValueKind.Number && field.Value.TryGetDecimal(out var number))
                        usage[field.Name] = usage.GetValueOrDefault(field.Name) + number;
            results.Add(new { filename, mediaType, response = NativeMediaOptions.SafeResult(raw, key, remote ? value : null) });
        }

        var promptTokens = Tokens("prompt_tokens", "input_tokens");
        var completionTokens = Tokens("completion_tokens", "output_tokens");
        var total = usage.ContainsKey("total_tokens") ? Tokens("total_tokens", "total_tokens")
            : (int)Math.Min((long)promptTokens + completionTokens, int.MaxValue);
        return new() { Id = $"chatcmpl_{Guid.NewGuid():N}", Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Model = request.Model,
            Choices = [new() { Index = 0, FinishReason = "stop", Message = new() { Role = "assistant", Content = string.Join("\n\n", texts) } }],
            Usage = usage.Count > 0 ? new() { PromptTokens = promptTokens, CompletionTokens = completionTokens, TotalTokens = total } : null,
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(NativeMediaOptions.Metadata(Id,
                new { strategy, fileCount = files.Length, outputFormat = "markdown", files = results, usage }), Json) } };

        int Tokens(string field, string alternate) => (int)Math.Clamp(usage.GetValueOrDefault(field, usage.GetValueOrDefault(alternate)), 0, int.MaxValue);
    }

    private static (string Value, string? Filename, bool Remote, string? MediaType) FileInput(ChatMessageContentPart part)
    {
        var (data, filename) = part switch
        {
            ChatMessageFilePart { File: { FileId: null, FileData: { } value } file } => (value.Trim(), file.Filename),
            ChatMessageImagePart { ImageUrl.Url: { } value } => (value.Trim(), null),
            _ => throw new ProviderRequestException("DocsRouter OCR requires inline data or a document URL, not a file ID.", 422)
        };
        if (Uri.TryCreate(data, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0)
            return (data, filename, true, null); // Forward to DocsRouter; do not download user URLs in the gateway.
        var inline = data.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? EmbeddedAttachment.FromDataUrl(data, filename)
            : EmbeddedAttachment.FromBase64(data, "application/octet-stream", filename);
        return (Convert.ToBase64String(inline.Bytes), inline.Filename, false, inline.MediaType);
    }
}
