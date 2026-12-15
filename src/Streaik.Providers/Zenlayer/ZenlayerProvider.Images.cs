using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class ZenlayerProvider : IImageModelRoutingProvider, IStreamingImagesProvider
{
    private readonly ZenImageEndpoints images = new(clients, credentials, Id, "v1/", multipartOnly: true);

    public Task<bool> IsImageModelAsync(string model, CancellationToken ct) => Task.FromResult(ZenModelType.For(model) == "image");

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => IsWan(request.Model) ? WanImageAsync(request.Model, request.Prompt, request.N, request.Size, request.OutputFormat, [], request.AdditionalProperties, headers, ct)
            : images.GenerateAsync(request, headers, ct);

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsWan(request.Model)) return await images.EditAsync(request, headers, ct);
        if (request.Mask is not null || request.MaskFile is not null) throw new ProviderRequestException("Wan images do not support masks.", 422);
        var inputs = (request.Images ?? []).Select(image => image.ImageUrl ?? throw new ProviderRequestException("A Wan image input is required.")).ToList();
        foreach (var file in request.ImageFiles ?? []) inputs.Add(await CompatibleImageGeneration.DataImageAsync(file, ct));
        return await WanImageAsync(request.Model, request.Prompt, request.N, request.Size, request.OutputFormat, inputs, request.AdditionalProperties, headers, ct);
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateImageAsync(request, headers, ct), false, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(EditImageAsync(request, headers, ct), true, ct);

    private static bool IsWan(string model) => model.Contains("wan2.7-image", StringComparison.OrdinalIgnoreCase);
    private static readonly HashSet<string> WanControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "prompt", "files", "n", "size", "stream", "partial_images", "output_format", "response_format", "quality", "background" };

    private async Task<OpenAIImagesResponse> WanImageAsync(string model, string prompt, int? n, string? size, string? format,
        List<string> references, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = Read(Id, options, WanControls);
        var parameters = TakeObject(body, "parameters");
        if (body.Remove("seed", out var seed)) parameters["seed"] = seed;
        if (n is { } count) Set(parameters, "n", count);
        if (size is not null) Set(parameters, "size", size);
        var content = new JsonArray(references.Select(image => (JsonNode)new JsonObject { ["image"] = image }).ToArray());
        content.Add(new JsonObject { ["text"] = prompt });
        Set(body, "model", model);
        Set(body, "parameters", parameters);
        Set(body, "input", new { messages = new[] { new { role = "user", content } } });

        using var client = CreateClient();
        var key = ApiKey();
        var (raw, _) = await NativeHttp.PostJsonAsync(client, "v1/services/aigc/multimodal-generation/generation", body, Bearer(key), headers, Json, ct);
        var urls = Array(Property(Property(raw, "output"), "choices"))
            .SelectMany(choice => Array(Property(Property(choice, "message"), "content")))
            .Select(part => String(part, "image")).OfType<string>().ToArray();
        var deliveryBody = ToObject(raw);
        if (urls.Length > 0 && Property(raw, "data").ValueKind != JsonValueKind.Array)
            deliveryBody["data"] = JsonSerializer.SerializeToNode(urls.Select(url => new { url }), Json);
        var result = CompatibleImageGeneration.ReadResult(JsonSerializer.SerializeToElement(deliveryBody, Json), Id, format ?? "png");
        using var delivery = CreateClient(Id + "-assets");
        await CompatibleImageGeneration.InlineImagesAsync(delivery, result, ct);
        // The compatibility shape includes only inline images; keep the original Wan envelope in provider metadata.
        result.AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(Metadata(Id, SafeMediaResult(raw, key, urls)), Json) };
        return result;
    }

    private static Dictionary<string, JsonElement> TakeObject(Dictionary<string, JsonElement> body, string field)
        => !body.Remove(field, out var value) ? new(StringComparer.Ordinal) : value.ValueKind == JsonValueKind.Object
            ? ReadFlat(Id, value.EnumerateObject().ToDictionary(p => p.Name, p => p.Value), new HashSet<string>(StringComparer.OrdinalIgnoreCase))
            : throw new ProviderRequestException($"Zenlayer {field} must be an object.");
}
