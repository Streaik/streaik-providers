using System.Buffers.Binary;
using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class NLPCloudProvider
{
    private static readonly HashSet<string> EmbeddingControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "sentences", "dimensions", "encoding_format", "user" };

    public async Task<OpenAIEmbeddingResponse> EmbedAsync(OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => (await EmbedWithMetadataAsync(request, headers, ct)).Result;

    public async Task<(OpenAIEmbeddingResponse Result, JsonElement Body, Dictionary<string, string?> Headers)> EmbedWithMetadataAsync(
        OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var segments = request.Model.Split('/');
        if (!(segments.Length == 1 && ValidSegment(segments[0])
            || segments.Length == 2 && segments[0] == "custom_model" && ValidSegment(segments[1])))
            throw new ProviderRequestException("Invalid NLPCloud embedding model.");
        if (request.Dimensions is not null || request.User is not null)
            throw new ProviderRequestException("NLPCloud embeddings do not support dimensions or user.");
        var encoding = request.EncodingFormat?.ToLowerInvariant();
        if (encoding is not (null or "float" or "base64"))
            throw new ProviderRequestException("Unsupported embedding encoding_format.");
        var sentences = request.Input.ValueKind == JsonValueKind.String ? [request.Input] : Array(request.Input).ToArray();
        if (sentences.Length == 0 || sentences.Any(value => value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString())))
            throw new ProviderRequestException("NLPCloud embeddings require nonempty text strings.");

        var payload = NativeMediaOptions.Read(Id, request.AdditionalProperties, EmbeddingControls);
        NativeMediaOptions.Set(payload, "sentences", sentences);
        var path = Path(request.Model + "/embeddings", payload, false);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, path, payload, Auth(key), headers, Json, ct);
        var vectors = Property(body, "embeddings");
        if (vectors.ValueKind != JsonValueKind.Array || vectors.GetArrayLength() != sentences.Length)
            throw new JsonException("NLPCloud did not return one embedding per input.");
        var data = vectors.EnumerateArray().Select((vector, index) =>
        {
            if (vector.ValueKind != JsonValueKind.Array || vector.GetArrayLength() == 0)
                throw new JsonException("NLPCloud returned an invalid embedding.");
            var values = vector.EnumerateArray().Select(value =>
                value.ValueKind == JsonValueKind.Number && value.TryGetSingle(out var number) && float.IsFinite(number)
                    ? number : throw new JsonException("NLPCloud returned an invalid embedding value.")).ToArray();
            var embedding = vector;
            if (encoding == "base64")
            {
                var bytes = new byte[values.Length * sizeof(float)];
                for (var i = 0; i < values.Length; i++) BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * sizeof(float)), values[i]);
                embedding = JsonSerializer.SerializeToElement(Convert.ToBase64String(bytes), Json);
            }
            return new OpenAIEmbeddingData { Index = index, Embedding = embedding };
        }).ToArray();
        return (new() { Model = request.Model, Data = data, Usage = new() { PromptTokens = 0, TotalTokens = 0 } },
            NativeMediaOptions.SafeResult(body, key), NativeHttp.SafeResponseMetadataHeaders(upstream));
    }
}
