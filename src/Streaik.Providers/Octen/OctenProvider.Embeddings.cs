using System.Buffers.Binary;
using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Octen;

internal sealed partial class OctenProvider : IEmbeddingMetadataProvider
{
    private static readonly HashSet<string> EmbeddingControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "dimensions", "encoding_format", "user" };

    internal static bool IsVlEmbedding(string model) => model is "octen-vl-embedding" or "octen-vl-embedding-large";

    public async Task<OpenAIEmbeddingResponse> EmbedAsync(OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => (await EmbedWithMetadataAsync(request, headers, ct)).Result;

    public async Task<(OpenAIEmbeddingResponse Result, JsonElement Body, Dictionary<string, string?> Headers)> EmbedWithMetadataAsync(
        OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!EmbeddingDimensions.TryGetValue(request.Model, out var maxDimensions))
            throw new ProviderRequestException("Unknown Octen embedding model.", 404);
        if (request.EncodingFormat is not (null or "float" or "base64"))
            throw new ProviderRequestException("Octen supports float or base64 embedding output.");

        var multimodal = IsVlEmbedding(request.Model);
        var payload = NativeMediaOptions.Read(Id, request.AdditionalProperties, EmbeddingControls);
        NativeMediaOptions.Set(payload, "model", request.Model);
        if (request.Dimensions is { } dimension) NativeMediaOptions.Set(payload, "dimension", dimension);
        if (payload.TryGetValue("dimension", out var dim) && (dim.ValueKind != JsonValueKind.Number
            || !dim.TryGetInt32(out var size) || size < 1 || size > maxDimensions))
            throw new ProviderRequestException($"Octen embedding dimensions must be between 1 and {maxDimensions}.");

        var inputs = GetEmbeddingContents(request.Input, multimodal);
        payload["input"] = multimodal
            ? Element(new { contents = inputs.Select(input => input.ValueKind == JsonValueKind.String ? Element(new { text = input.GetString() }) : input) })
            : Element(inputs);
        var expected = multimodal && payload.GetValueOrDefault("enable_fusion").ValueKind == JsonValueKind.True ? 1 : inputs.Length;

        var key = ApiKey();
        using var client = CreateClient();
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, multimodal ? "vl-embedding" : "embedding", payload, NativeHttp.Bearer(key), headers, Json, ct);
        CheckNativeError(body, key);
        var data = Property(body, "data");
        var results = Property(data, "results");
        if (results.ValueKind != JsonValueKind.Array || results.GetArrayLength() != expected)
            throw new JsonException("Octen did not return the expected number of embeddings.");
        var vectors = new OpenAIEmbeddingData[expected];
        foreach (var row in results.EnumerateArray())
        {
            var index = Property(row, "index");
            if (index.ValueKind != JsonValueKind.Number || !index.TryGetInt32(out var i) || i < 0 || i >= expected || vectors[i] is not null)
                throw new JsonException("Octen returned an invalid embedding index.");
            vectors[i] = new() { Index = i, Embedding = EncodeVector(Property(row, "embedding"), request.EncodingFormat == "base64") };
        }
        var usage = Property(Property(body, "meta"), "usage");
        var tokens = Property(usage, "input_tokens") is { ValueKind: JsonValueKind.Number } count && count.TryGetInt32(out var n) ? n : 0;
        return (new() { Model = String(data, "model") ?? request.Model, Data = vectors, Usage = new() { PromptTokens = tokens, TotalTokens = tokens } },
            Safe(body, key), NativeHttp.SafeResponseMetadataHeaders(upstream));
    }

    private static JsonElement[] GetEmbeddingContents(JsonElement input, bool multimodal)
    {
        if (multimodal && input.ValueKind == JsonValueKind.Object) input = Property(input, "contents");
        JsonElement[] contents = input.ValueKind switch
        {
            JsonValueKind.String => [input],
            JsonValueKind.Array => input.EnumerateArray().ToArray(),
            _ => throw new ProviderRequestException("Octen requires text input, or contents for a VL embedding; token IDs are not supported.")
        };
        if (contents.Length == 0 || contents.Length > (multimodal ? 20 : 1000))
            throw new ProviderRequestException("Invalid Octen embedding batch size.");
        var images = 0;
        var videos = 0;
        foreach (var item in contents)
        {
            if (item.ValueKind == JsonValueKind.String) continue;
            if (!multimodal || item.ValueKind != JsonValueKind.Object || item.EnumerateObject().Count() != 1)
                throw new ProviderRequestException("Each Octen VL embedding item must contain exactly one of text, image, or video.");
            var field = item.EnumerateObject().First();
            if (field.Name is not ("text" or "image" or "video") || field.Value.ValueKind != JsonValueKind.String)
                throw new ProviderRequestException("Octen VL embedding items require a string text, image, or video field.");
            if (field.Name == "image") images++;
            if (field.Name == "video") videos++;
        }
        if (images > 5 || videos > 1) throw new ProviderRequestException("Octen VL embedding accepts at most five images and one video.");
        return contents;
    }

    private static JsonElement EncodeVector(JsonElement vector, bool base64)
    {
        if (vector.ValueKind != JsonValueKind.Array || vector.GetArrayLength() == 0)
            throw new JsonException("Octen returned an empty or invalid embedding vector.");
        var bytes = base64 ? new byte[checked(vector.GetArrayLength() * sizeof(float))] : null;
        var offset = 0;
        foreach (var component in vector.EnumerateArray())
        {
            if (component.ValueKind != JsonValueKind.Number || !component.TryGetSingle(out var value) || !float.IsFinite(value))
                throw new JsonException("Octen returned an invalid embedding component.");
            if (bytes is not null) BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(offset), value);
            offset += sizeof(float);
        }
        return bytes is null ? vector : Element(Convert.ToBase64String(bytes));
    }
}
