using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class TwelveLabsRegistration
{
    public static IServiceCollection AddTwelveLabs(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, "twelvelabs", "https://api.twelvelabs.io/v1.3/");
        return services.AddProvider<TwelveLabsProvider>("twelvelabs");
    }
}

internal sealed class TwelveLabsProvider(IHttpClientFactory clients, IProviderCredentials credentials) : IModelListingProvider, IEmbeddingMetadataProvider
{
    private const string Id = "twelvelabs";

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id))) yield break;
        await Task.CompletedTask;
        foreach (var id in new[] { "marengo3.5", "marengo3.0" })
            yield return new Model { Id = id, Name = id, Type = "embedding", OwnedBy = "TwelveLabs" };
    }

    public async Task<OpenAIEmbeddingResponse> EmbedAsync(OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => (await EmbedWithMetadataAsync(request, headers, ct)).Result;

    public async Task<(OpenAIEmbeddingResponse Result, JsonElement Body, Dictionary<string, string?> Headers)> EmbedWithMetadataAsync(
        OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var defaultInputType = request.Model switch
        {
            "marengo3.0" => "text",
            "marengo3.5" => "multi_input",
            _ => throw new ProviderRequestException("Unsupported TwelveLabs embedding model.")
        };
        var native = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true);
        var inputType = defaultInputType;
        if (request.Model == "marengo3.0" && native.TryGetValue("input_type", out var requestedType))
        {
            if (requestedType.ValueKind != JsonValueKind.String ||
                requestedType.GetString() is not { } type ||
                type is not ("text" or "image" or "text_image" or "audio" or "video" or "multi_input"))
                throw new ProviderRequestException("Unsupported TwelveLabs embedding input_type for this model.");
            inputType = type;
        }
        if (request.User is not null) throw new ProviderRequestException("TwelveLabs does not support the user field.");
        var encoding = request.EncodingFormat?.ToLowerInvariant() ?? "float";
        if (encoding is not ("float" or "base64")) throw new ProviderRequestException("Expected float or base64 encoding_format.");
        var inputs = request.Input.ValueKind is JsonValueKind.String or JsonValueKind.Object
            ? [request.Input] : Array(request.Input).ToArray();
        if (inputs.Length == 0 || inputs.Any(input =>
            input.ValueKind == JsonValueKind.String ? string.IsNullOrEmpty(input.GetString())
            : inputType is not ("multi_input" or "image" or "text_image" or "audio" or "video") || input.ValueKind != JsonValueKind.Object))
            throw new ProviderRequestException("TwelveLabs embeddings require nonempty text or a supported native input object.");

        foreach (var field in new[] { "input", "model", "encoding_format", "dimensions", "user", "text", "multi_input", "image", "text_image", "audio", "video" }.Where(field => field != inputType))
            native.Remove(field);
        var dimensions = request.Dimensions;
        if (dimensions is null && native.TryGetValue("embedding_dimension", out var dimension))
        {
            if (dimension.ValueKind != JsonValueKind.Number || !dimension.TryGetInt32(out var value))
                throw new ProviderRequestException("embedding_dimension must be an integer.");
            dimensions = value;
        }
        if (dimensions is not null)
        {
            if (request.Model == "marengo3.0") throw new ProviderRequestException("Marengo 3.0 does not support dimensions.");
            if (dimensions is not (128 or 256 or 512)) throw new ProviderRequestException("Marengo 3.5 dimensions must be 128, 256, or 512.");
            Set(native, "embedding_dimension", dimensions.Value);
        }
        Set(native, "model_name", request.Model);
        Set(native, "input_type", inputType);
        var inputFields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (native.TryGetValue(inputType, out var existing))
        {
            if (existing.ValueKind != JsonValueKind.Object) throw new ProviderRequestException($"{inputType} must be an object.");
            foreach (var field in existing.EnumerateObject()) inputFields[field.Name] = field.Value;
        }

        var batch = inputs.Select(input =>
        {
            var fields = new Dictionary<string, JsonElement>(inputFields, StringComparer.Ordinal);
            if (input.ValueKind == JsonValueKind.String)
            {
                if (inputType is "image" or "audio" or "video") Set(fields, "media_source", new { url = input.GetString() });
                else Set(fields, "input_text", input);
            }
            else
            {
                foreach (var field in input.EnumerateObject()) fields[field.Name] = field.Value;
            }
            if (inputType == "multi_input")
            {
                var hasText = fields.TryGetValue("input_text", out var text)
                    && text.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(text.GetString());
                var hasMedia = fields.TryGetValue("media_sources", out var media)
                    && media.ValueKind == JsonValueKind.Array && media.GetArrayLength() > 0;
                if (!hasText && !hasMedia)
                    throw new ProviderRequestException("TwelveLabs multi_input requires input_text or media_sources.");
            }
            else if (inputType is "image" or "text_image")
            {
                if (!fields.TryGetValue("media_source", out var media) || media.ValueKind != JsonValueKind.Object)
                    throw new ProviderRequestException("TwelveLabs image inputs require a media_source object.");
                if (inputType == "text_image" && (!fields.TryGetValue("input_text", out var text)
                    || text.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(text.GetString())))
                    throw new ProviderRequestException("TwelveLabs text_image inputs require input_text.");
            }
            return fields;
        }).ToArray();

        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var vectors = new List<OpenAIEmbeddingData>(inputs.Length);
        var upstream = new List<JsonElement>(inputs.Length);
        var responseHeaders = new Dictionary<string, string?>();
        var tokens = 0;
        var hasCompleteUsage = true;
        foreach (var fields in batch)
        {
            ct.ThrowIfCancellationRequested();
            Set(native, inputType, fields);
            var (body, resultHeaders) = await NativeHttp.PostJsonAsync(client, "embed-v2", native,
                auth => auth.Add("x-api-key", key), headers, Json, ct);
            var data = Property(body, "data");
            if (data.ValueKind != JsonValueKind.Array || data.GetArrayLength() != 1)
                throw new JsonException("Expected one TwelveLabs embedding per input.");
            var vector = Property(data[0], "embedding");
            if (vector.ValueKind != JsonValueKind.Array || vector.GetArrayLength() == 0)
                throw new JsonException("Expected a nonempty TwelveLabs vector.");
            var bytes = encoding == "base64" ? new byte[vector.GetArrayLength() * sizeof(float)] : null;
            var offset = 0;
            foreach (var item in vector.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Number || !item.TryGetSingle(out var value) || !float.IsFinite(value))
                    throw new JsonException("Expected finite TwelveLabs vector values.");
                if (bytes is not null) BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(offset), value);
                offset += sizeof(float);
            }
            vectors.Add(new() { Index = vectors.Count, Embedding = bytes is null ? vector : JsonSerializer.SerializeToElement(Convert.ToBase64String(bytes)) });
            var usage = Property(body, "usage");
            if (usage.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) hasCompleteUsage = false;
            else
            {
                var modalities = Property(usage, "input_tokens");
                if (modalities.ValueKind != JsonValueKind.Object) throw new JsonException("Invalid TwelveLabs token usage.");
                foreach (var modality in modalities.EnumerateObject())
                {
                    if (modality.Value.ValueKind != JsonValueKind.Number || !modality.Value.TryGetInt32(out var count)
                        || count < 0 || count > int.MaxValue - tokens) throw new JsonException("Invalid TwelveLabs token count.");
                    tokens += count;
                }
            }
            upstream.Add(SafeResult(body, key));
            responseHeaders = NativeHttp.SafeResponseMetadataHeaders(resultHeaders);
        }
        return (new OpenAIEmbeddingResponse { Model = request.Model, Data = vectors,
            Usage = hasCompleteUsage ? new() { PromptTokens = tokens, TotalTokens = tokens } : null! },
            JsonSerializer.SerializeToElement(new { results = upstream }), responseHeaders);
    }
}
