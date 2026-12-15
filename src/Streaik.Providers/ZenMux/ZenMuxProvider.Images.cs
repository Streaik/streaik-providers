using System.Text.Json;
using Streaik.OpenAI.Models;

namespace Streaik.Providers;

internal sealed partial class ZenMuxProvider : IImageModelRoutingProvider, IStreamingImagesProvider
{
    private readonly ZenImageEndpoints images = new(clients, credentials, Id);

    public Task<bool> IsImageModelAsync(string model, CancellationToken ct) => Task.FromResult(ZenModelType.For(model) == "image");

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => images.GenerateAsync(request, headers, ct);

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => images.EditAsync(request, headers, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => images.StreamAsync(request, headers, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => images.StreamAsync(request, headers, ct);
}
