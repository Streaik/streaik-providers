using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.ZeroG;

public static class ZeroGRegistration
{
    public static IServiceCollection AddZeroG(this IServiceCollection services)
    {
        services.AddMemoryCache();
        ProviderServiceCollectionExtensions.AddClient(services, ZeroGProvider.Id, "https://router-api.0g.ai/v1/");
        return services.AddProvider<ZeroGProvider>(ZeroGProvider.Id, "X-0G-Provider-Address", "X-0G-Provider-Identity", "X-0G-Provider-Sort",
            "X-0G-Provider-Trust-Mode", "X-0G-Provider-Allow-Fallbacks", "X-0G-Provider-Max-Price-Usd-Prompt",
            "X-0G-Provider-Max-Price-Usd-Completion", "X-0G-Provider-Max-Price-Usd-Image");
    }
}

internal sealed class ZeroGProvider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IImageProvider, INativeAudioTranscriptionProvider, ITranscriptionProvider
{
    internal const string Id = "zerog";
    private const string CatalogCacheKey = Id + "-public-models";
    private static readonly HashSet<string> ImageControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "stream", "partial_images", "response_format" };
    private readonly CompatibleTranscriptionEndpoints transcription = new(clients, credentials, Id, path: "audio/transcriptions",
        includeResponseMetadata: true, batchResponseFormat: "json", parseSubRip: true, sanitizeResponseMetadata: true, booleanQueryField: "verify_tee");

    protected override bool AcceptChatOptionEnvelopes => true;

    private async Task<JsonElement> CatalogAsync(CancellationToken ct)
    {
        if (cache.TryGetValue(CatalogCacheKey, out JsonElement cached)) return cached;
        using var client = CreateClient();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var result = await NativeHttp.GetAsync<JsonElement>(client, "models", _ => { }, deadline.Token);
        var items = Property(result, "data");
        if (items.ValueKind != JsonValueKind.Array) throw new JsonException("Missing 0G model catalog.");
        return cache.Set(CatalogCacheKey, items, TimeSpan.FromMinutes(2));
    }

    private async Task<JsonElement> FindModelAsync(string model, CancellationToken ct)
    {
        try { return (await CatalogAsync(ct)).EnumerateArray().FirstOrDefault(item => String(item, "id") == model); }
        catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or JsonException or OperationCanceledException)
        { return default; } // A temporary discovery outage should not block an inference request.
    }

    private static string? ModelType(JsonElement item) => (String(item, "type") ?? String(item, "service_type")) switch
    {
        "text-to-image" or "image" => "image",
        "speech-to-text" or "transcription" => "transcription",
        "chatbot" or "chat" or "language" or "model" or null => "chat",
        _ => null // Don't advertise a modality whose inference contract isn't implemented.
    };

    internal async Task<string?> ResolveModelTypeAsync(string model, CancellationToken ct)
        => ModelType(await FindModelAsync(model, ct)) switch
        {
            "image" => "image",
            "transcription" => "transcription",
            _ when model is "z-image" or "z-image-turbo" => "image",
            _ when model is "whisper-large-v3" or "openai/whisper-large-v3" => "transcription",
            _ => null
        };

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var item in (await CatalogAsync(ct)).EnumerateArray())
        {
            if (String(item, "id") is not { Length: > 0 } id || ModelType(item) is not { } type) continue;
            yield return new() { Id = id, Type = type, Name = String(item, "name") ?? id, OwnedBy = String(item, "owned_by") ?? Id,
                Created = ProviderModelJson.ReadCreated(item), Description = String(item, "description"),
                ContextWindow = PositiveInt(item, "context_length"), MaxTokens = PositiveInt(item, "max_completion_tokens"), Tags = Tags(item),
                Pricing = type == "chat" ? ProviderPrices.ReadPair(Property(item, "pricing_usd"), "prompt", "completion") : null };
        }
    }

    private static int? PositiveInt(JsonElement model, string name) => Property(model, name) is { ValueKind: JsonValueKind.Number } value
        && value.TryGetInt32(out var number) && number > 0 ? number : null;

    private static IEnumerable<string>? Tags(JsonElement item)
    {
        var supported = Array(Property(item, "supported_parameters")).Where(value => value.ValueKind == JsonValueKind.String)
            .Select(value => value.GetString()).ToHashSet(StringComparer.Ordinal);
        List<string> tags = [];
        if (supported.Contains("tools")) tags.Add("tools");
        if (supported.Contains("reasoning_effort")) tags.Add("reasoning");
        if (Array(Property(Property(item, "architecture"), "input_modalities")).Any(value => value.ValueKind == JsonValueKind.String && value.GetString() == "image"))
            tags.Add("vision");
        return tags.Count > 0 ? tags : null;
    }

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.PartialImages is > 0) throw new ProviderRequestException("0G only returns completed images.", 422);
        var key = ApiKey();
        var body = NativeMediaOptions.Read(Id, request.AdditionalProperties, ImageControls);
        NativeMediaOptions.Set(body, "model", request.Model);
        NativeMediaOptions.Set(body, "prompt", request.Prompt);
        NativeMediaOptions.Set(body, "response_format", "b64_json");
        if (request.Size is { Length: > 0 } size) NativeVideoMedia.Default(body, "size", size);
        if (request.N is { } count) NativeVideoMedia.Default(body, "n", count);
        if (body.Remove("aspect_ratio", out var ratio) && !body.ContainsKey("size") && ratio.ValueKind == JsonValueKind.String)
            throw new ProviderRequestException("0G image generation uses size, not aspect ratio.", 422);

        bool async;
        if (body.Remove("async", out var requested))
        {
            if (requested.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new ProviderRequestException("'async' must be a boolean.");
            async = requested.GetBoolean();
        }
        else async = Property(await FindModelAsync(request.Model, ct), "async_supported").ValueKind == JsonValueKind.True;

        using var client = CreateClient();
        if (!async)
        {
            var (response, responseHeaders) = await NativeHttp.PostJsonAsync(client, "images/generations", body, Bearer(key), headers, Json, ct);
            return ImageResult(response, response, key, NativeHttp.SafeResponseMetadataHeaders(responseHeaders));
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromMinutes(5));
        var token = budget.Token;
        using var submit = NativeHttp.Post("async/images/generations", body, Bearer(key), headers, Json, "application/json");
        using var accepted = await NativeHttp.SendAsync(client, submit, token);
        var job = await NativeHttp.ReadAsync<JsonElement>(accepted, Json, token);
        var jobId = String(job, "jobId");
        var provider = String(job, "provider_address");
        if (!NativeVideoMedia.ValidId(jobId) || !NativeVideoMedia.ValidId(provider)) throw new JsonException("Invalid 0G async image job handle.");
        var path = $"async/jobs/{Uri.EscapeDataString(jobId!)}?provider_address={Uri.EscapeDataString(provider!)}";
        var delay = RetryDelay(accepted);
        while (true)
        {
            await Task.Delay(delay, token);
            using var requestMessage = new HttpRequestMessage(HttpMethod.Get, path);
            Bearer(key)(requestMessage.Headers);
            NativeHttp.ApplyHeaders(requestMessage, headers);
            using var poll = await NativeHttp.SendAsync(client, requestMessage, token);
            var outcome = await NativeHttp.ReadAsync<JsonElement>(poll, Json, token);
            switch (String(outcome, "status"))
            {
                case "pending": case "running": delay = RetryDelay(poll); break;
                case "completed": return ImageResult(Property(outcome, "data"), outcome, key, NativeHttp.SafeResponseMetadataHeaders(poll));
                case "failed": case "canceled": case "cancelled": throw new ProviderRequestException(NativeVideoMedia.Failure(outcome, key, "0G image generation failed."), 502);
                default: throw new JsonException("Unexpected 0G image job status.");
            }
        }
    }

    private static TimeSpan RetryDelay(HttpResponseMessage response)
    {
        var retry = response.Headers.RetryAfter;
        var delay = retry?.Delta ?? retry?.Date - DateTimeOffset.UtcNow ?? TimeSpan.FromSeconds(2.5);
        return delay <= TimeSpan.Zero ? TimeSpan.Zero : delay > TimeSpan.FromMinutes(5) ? TimeSpan.FromMinutes(5) : delay;
    }

    private static OpenAIImagesResponse ImageResult(JsonElement body, JsonElement envelope, string key, object headers)
    {
        if (Property(body, "data").ValueKind != JsonValueKind.Array) throw new JsonException("Missing 0G image data.");
        var result = body.Deserialize<OpenAIImagesResponse>(Json) ?? throw new JsonException("Missing 0G image result.");
        if (result.Data is not { Count: > 0 } images || images.Any(image => string.IsNullOrEmpty(image.B64Json)))
            throw new JsonException("0G did not return Base64 images.");
        result.Data = images.ConvertAll(image => new OpenAIImageData { B64Json = image.B64Json, RevisedPrompt = image.RevisedPrompt });
        result.AdditionalProperties ??= new();
        JsonElement? trace = Property(envelope, "x_0g_trace") is { ValueKind: JsonValueKind.Object } metadata
            ? NativeMediaOptions.SafeResult(metadata, key) : null;
        if (trace is { } value) result.AdditionalProperties["x_0g_trace"] = value;
        result.AdditionalProperties["providerMetadata"] = JsonSerializer.SerializeToElement(NativeMediaOptions.Metadata(Id,
            new { x_0g_trace = trace, headers }), Json);
        return result;
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("0G image editing is not supported on this route.", 422);

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => transcription.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => TranscribeNativeAsync(model, request, headers, ct, null);

    internal Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers,
        CancellationToken ct, string? verifyTee)
        => request["stream"] == "true" ? throw new ProviderRequestException("0G transcription does not support streaming.", 422)
            : transcription.NativeAsync(model, request, headers, ct, queryValue: verifyTee);
}
