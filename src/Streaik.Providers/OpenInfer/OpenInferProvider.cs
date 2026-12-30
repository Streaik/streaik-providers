using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class OpenInferRegistration
{
    public static IServiceCollection AddOpenInfer(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, OpenInferProvider.Id, "https://api.openinfer.ai/v1/");
        return services.AddProvider<OpenInferProvider>(OpenInferProvider.Id);
    }
}

internal sealed class OpenInferProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IResponsesProvider, IMessagesProvider, IImageModelRoutingProvider
{
    internal const string Id = "openinfer";
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01",
        providerOptionsEnvelope: true, legacyMetadata: true, observe: CaptureRequestId, errorCode: ErrorCode);

    private static string? ErrorCode(JsonElement body) => String(Property(body, "error"), "code");
    protected override Func<JsonElement, string?> NativeErrorCode => ErrorCode;

    // The inherited listing sends the caller's bearer key and keeps the complete native slug.
    protected override IEnumerable<string?> ReadModelTypes(JsonElement model) => String(model, "type") switch
    {
        "text_gen" => ["language"],
        "image_gen" => ["image"],
        _ => []
    };

    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct)
    {
        await foreach (var item in ListModelsAsync(ct))
            if (item.Id == model && item.Type == "image") return true;
        return false;
    }

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
    {
        if (stream) (request.StreamOptions ??= new()).IncludeUsage ??= true;
        return base.ChatPayload(request, stream);
    }

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamResponseAsync(request, headers, ct);

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamMessageAsync(request, headers, ct);

    protected override Action<object, HttpResponseMessage> ObserveTextResponse => CaptureRequestId;

    private static void CaptureRequestId(object value, HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("x-request-id", out var ids) || ids.FirstOrDefault() is not { } id) return;
        var metadata = JsonSerializer.SerializeToElement(new { request_id = id });
        switch (value)
        {
            case ChatCompletion chat: (chat.MetadataExtensions ??= new()).TryAdd(Id, metadata); break;
            case ChatCompletionUpdate { Usage: not null } chunk:
                var existing = chunk.AdditionalProperties?.GetValueOrDefault("metadata") ?? default;
                if (existing.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.Object)) break;
                var fields = existing.ValueKind == JsonValueKind.Object ? existing.Deserialize<Dictionary<string, JsonElement>>()! : new();
                fields.TryAdd(Id, metadata);
                (chunk.AdditionalProperties ??= new())["metadata"] = JsonSerializer.SerializeToElement(fields);
                break;
            case ResponseResult result: (result.Metadata ??= new()).TryAdd(Id, metadata); break;
            case ResponseCompleted { Response: { } completed }: CaptureRequestId(completed, response); break;
            case ResponseIncompleteEvent { Response: { } incomplete }: CaptureRequestId(incomplete, response); break;
            case ResponseFailed { Response: { } failed }: CaptureRequestId(failed, response); break;
            case MessagesResponse message: (message.Metadata ??= new()).TryAdd(Id, metadata); break;
            case MessageStreamPart { Type: "message_start", Message: { } start }: (start.Metadata ??= new()).TryAdd(Id, metadata); break;
        }
    }

    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase) { "model", "prompt" };

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Prompt) || request.N is not (null or 1) || request.Stream == true
            || request.ResponseFormat is not (null or "b64_json") || request.OutputFormat is not (null or "png"))
            throw new ProviderRequestException("OpenInfer requires a prompt and returns one non-streaming base64 PNG.");
        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, Reserved);
        var steps = Number("steps");
        var seed = Number("seed");
        if (steps is < 1 or > 8 || seed < 0) throw new ProviderRequestException("OpenInfer requires 1–8 steps and a non-negative seed.");
        var payload = new { request.Model, request.Prompt, steps, seed, n = 1, response_format = "b64_json", request.Size };
        using var client = CreateClient();
        client.Timeout = TimeSpan.FromMinutes(6);
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, "images/generations", payload, ChatAuth(), headers, Json, ct, errorCode: ErrorCode);
        var result = body.Deserialize<OpenAIImagesResponse>(Json);
        if (result?.Data is not [{ B64Json.Length: > 0 }]) throw new JsonException("Missing OpenInfer PNG.");
        result.OutputFormat = "png";
        var metadata = NativeMediaOptions.Metadata(Id, new { headers = NativeHttp.SafeResponseMetadataHeaders(upstream), usage = NativeUsage(body) });
        (result.AdditionalProperties ??= new())["providerMetadata"] = JsonSerializer.SerializeToElement(metadata, Json);
        return result;

        long? Number(string name)
        {
            if (!options.TryGetValue(name, out var value)) return null;
            return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number
                : throw new ProviderRequestException($"OpenInfer {name} must be an integer.");
        }
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("OpenInfer supports text-to-image generation only.", 422);
}
