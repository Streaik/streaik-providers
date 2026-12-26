using System.Buffers.Binary;
using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class PerplexityProvider
{
    private static readonly HashSet<string> EmbeddingFields = new(StringComparer.OrdinalIgnoreCase) { "model", "input", "dimensions", "encoding_format", "user" };

    public async Task<OpenAIEmbeddingResponse> EmbedAsync(OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => (await EmbedWithMetadataAsync(request, headers, ct)).Result;

    public async Task<(OpenAIEmbeddingResponse Result, JsonElement Body, Dictionary<string, string?> Headers)> EmbedWithMetadataAsync(
        OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (body, encoding) = EmbeddingBody(request);
        var raw = await SendAsync("v1/embeddings", body, headers, ct);
        if (Property(raw, "data") is not { ValueKind: JsonValueKind.Array } data) throw new JsonException("Missing Perplexity embeddings.");
        var wire = Fields(raw);
        if (encoding is "float" or "base64") wire["data"] = Value(Array(data).Select(ConvertItem).ToArray());
        var normalized = Value(wire);
        var flat = Array(Property(normalized, "data")).Where(item => Property(item, "embedding").ValueKind != JsonValueKind.Undefined)
            .Select(item => Read<OpenAIEmbeddingData>(item, Json)).ToArray();
        var usage = Property(raw, "usage") is { ValueKind: JsonValueKind.Object } native ? Read<OpenAIEmbeddingUsage>(native, Json) : new();
        return (new() { Model = String(raw, "model") ?? request.Model, Data = flat, Usage = usage }, normalized, []);

        Dictionary<string, JsonElement> ConvertItem(JsonElement item)
        {
            var result = Fields(item);
            if (Property(item, "data") is { ValueKind: JsonValueKind.Array } chunks)
                result["data"] = Value(Array(chunks).Select(ConvertItem).ToArray());
            else if (String(item, "embedding") is { } encoded)
            {
                byte[] bytes;
                try { bytes = Convert.FromBase64String(encoded); }
                catch (FormatException error) { throw new JsonException("Invalid Perplexity embedding encoding.", error); }
                if (encoding == "float") result["embedding"] = Value(bytes.Select(value => (int)unchecked((sbyte)value)).ToArray());
                else
                {
                    var floats = new byte[checked(bytes.Length * sizeof(float))];
                    for (var i = 0; i < bytes.Length; i++) BinaryPrimitives.WriteSingleLittleEndian(floats.AsSpan(i * sizeof(float)), unchecked((sbyte)bytes[i]));
                    result["embedding"] = Value(Convert.ToBase64String(floats));
                }
            }
            else throw new JsonException("Missing Perplexity embedding vector.");
            return result;
        }
    }

    private static (Dictionary<string, JsonElement> Body, string Encoding) EmbeddingBody(OpenAIEmbeddingRequest request)
    {
        var model = request.Model;
        var v2 = model is "pplx-embed-v2-context-0.6b" or "pplx-embed-v2-context-9b";
        if (!v2 && model is not ("pplx-embed-v1-0.6b" or "pplx-embed-v1-4b"))
            throw new ProviderRequestException("Unsupported Perplexity embeddings model.", 422);
        var fields = NativeMediaOptions.Read(Id, request.AdditionalProperties, EmbeddingFields);
        var input = request.Input;
        var items = input.ValueKind == JsonValueKind.String ? new[] { input } : Array(input).ToArray();
        if (items.Length is < 1 or > 512 || items.Any(item => item.ValueKind != items[0].ValueKind))
            throw new ProviderRequestException("Perplexity embeddings require 1–512 inputs of the same kind.");
        var kind = items[0].ValueKind;
        var images = kind == JsonValueKind.Object;
        if (kind == JsonValueKind.String ? items.Any(item => string.IsNullOrEmpty(item.GetString()))
            : !v2 || (kind == JsonValueKind.Array ? items.Sum(item => item.GetArrayLength()) > 16_000
                || items.Any(item => item.GetArrayLength() == 0 || Array(item).Any(chunk => chunk.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(chunk.GetString())))
                : !images || items.Length > 96 || items.Any(item => String(item, "type") != "image" || !InlineImage(String(item, "image"), false))
                    || items.Sum(item => (long)(String(item, "image")?.Length ?? 0)) > 20_000_000))
            throw new ProviderRequestException("Unsupported Perplexity embedding input or batch size.", 422);

        if (v2 && (NativeMediaOptions.StringOption(fields, "input_type") is not ("query" or "document")
            || kind != JsonValueKind.String && NativeMediaOptions.StringOption(fields, "input_type") != "document"))
            throw new ProviderRequestException("Specify input_type as query or document for Perplexity v2; images and chunks require document.");
        if (!v2 && fields.ContainsKey("input_type")) throw new ProviderRequestException("input_type is only supported by Perplexity v2 models.");
        if (fields.TryGetValue("num_chunks", out var count) && (!images || count.ValueKind != JsonValueKind.Number
            || !count.TryGetInt32(out var n) || n is not (1 or 2 or 4 or 8 or 16 or 32)))
            throw new ProviderRequestException("num_chunks is only supported for v2 images and must be 1, 2, 4, 8, 16, or 32.");
        if (request.Dimensions is { } dimensions)
        {
            if (model switch { "pplx-embed-v2-context-0.6b" => dimensions != 1024, "pplx-embed-v2-context-9b" => dimensions is not (1024 or 2048),
                _ => dimensions < 128 || dimensions > (model.EndsWith("4b", StringComparison.Ordinal) ? 2560 : 1024) || dimensions % 8 != 0 })
                throw new ProviderRequestException("Invalid dimensions for the selected Perplexity embedding model.");
            fields["dimensions"] = Value(dimensions);
        }
        var encoding = request.EncodingFormat ?? "float";
        if (encoding is not ("float" or "base64" or "base64_int8" or "base64_binary"))
            throw new ProviderRequestException("Unsupported Perplexity embedding encoding.");
        fields["encoding_format"] = Value(encoding == "base64_binary" ? encoding : "base64_int8");
        fields["model"] = Value(model);
        fields["input"] = input;
        return (fields, encoding);
    }

    private static bool InlineImage(string? value, bool gif) => value is { Length: > 0 } && (value.StartsWith("data:image/png;base64,", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("data:image/jpeg;base64,", StringComparison.OrdinalIgnoreCase) || value.StartsWith("data:image/webp;base64,", StringComparison.OrdinalIgnoreCase)
        || gif && value.StartsWith("data:image/gif;base64,", StringComparison.OrdinalIgnoreCase));
}
