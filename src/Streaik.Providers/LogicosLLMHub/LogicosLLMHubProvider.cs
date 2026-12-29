using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class LogicosLLMHubRegistration
{
    public static IServiceCollection AddLogicosLLMHub(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, LogicosLLMHubProvider.Id, "https://api.llmhub.one/v1/");
        PublicMediaDelivery.AddClient(services, LogicosLLMHubProvider.Delivery);
        return services.AddProvider<LogicosLLMHubProvider>(LogicosLLMHubProvider.Id);
    }
}

internal sealed class LogicosLLMHubProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IImageProvider, IStreamingImagesProvider
{
    internal const string Id = "logicosllmhub";
    internal const string Delivery = "logicosllmhub-delivery";
    public bool UsesScopedChatOptions => true;
    protected override bool AcceptChatOptionEnvelopes => true;
    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        var result = await NativeHttp.GetAsync<JsonElement>(client, "models", _ => { }, ct);
        foreach (var item in Array(result.ValueKind == JsonValueKind.Array ? result : Property(result, "data")))
        {
            if ((String(item, "model_name") ?? String(item, "id")) is not { Length: > 0 } model ||
                Property(item, "active").ValueKind == JsonValueKind.False ||
                Property(item, "supports_embeddings").ValueKind == JsonValueKind.True) continue;
            yield return new Model
            {
                Id = model, Name = String(item, "display_name") ?? String(item, "name") ?? model,
                OwnedBy = String(item, "owned_by") ?? Id, Description = ReadModelDescription(item),
                ContextWindow = ReadContextWindow(item), MaxTokens = ReadMaxTokens(item),
                Type = Property(item, "supports_image_generation").ValueKind == JsonValueKind.True ? "image" : "language"
            };
        }
    }

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        using var delivery = CreateClient(Delivery);
        var result = await CompatibleImageGeneration.GenerateInlineByDefaultAsync(client, delivery, Id, ApiKey(),
            request, headers, ct, requestDefaultFormat: false);
        result.Background ??= request.Background;
        result.Quality ??= request.Quality;
        result.Size ??= request.Size;
        return result;
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateStreamBatchAsync(request, headers, ct), false, ct);

    private async Task<OpenAIImagesResponse> GenerateStreamBatchAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var result = await GenerateImageAsync(request, headers, ct);
        using var delivery = CreateClient(Delivery);
        await CompatibleImageGeneration.InlineImagesAsync(delivery, result, ct);
        return result;
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("LogicosLLMHub does not support image edits.", 422);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("LogicosLLMHub does not support image edits.", 422);
}
