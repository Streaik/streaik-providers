using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class NomicProviderRegistration
{
    public static IServiceCollection AddNomic(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, NomicProvider.Id, "https://api-atlas.nomic.ai/");
        return services.AddProvider<NomicProvider>(NomicProvider.Id);
    }
}

internal sealed class NomicProvider(IHttpClientFactory clients, IProviderCredentials credentials) : IModelListingProvider, IEmbeddingMetadataProvider
{
    internal const string Id = "nomic";
    private static readonly string[] Models = ["nomic-embed-text-v1.5", "nomic-embed-text-v1", "nomic-embed-vision-v1.5", "nomic-embed-vision-v1"];
    private static readonly HashSet<string> EmbeddingControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "texts", "input", "encoding_format", "user", "dimensions", "urls", "images" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id))) yield break;
        foreach (var model in Models)
        {
            ct.ThrowIfCancellationRequested();
            yield return new Model { Id = model, Name = model, Type = "embedding", OwnedBy = "Nomic" };
        }
        await Task.CompletedTask;
    }

    public async Task<OpenAIEmbeddingResponse> EmbedAsync(OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => (await EmbedWithMetadataAsync(request, headers, ct)).Result;

    public async Task<(OpenAIEmbeddingResponse Result, JsonElement Body, Dictionary<string, string?> Headers)> EmbedWithMetadataAsync(
        OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var encoding = request.EncodingFormat?.ToLowerInvariant() ?? "float";
        if (encoding is not ("float" or "base64") || request.Dimensions is <= 0 || request.User is not null)
            throw new ProviderRequestException("Nomic supports float or base64 embeddings, positive dimensions, and no user field.");
        var inputs = request.Input.ValueKind switch
        {
            JsonValueKind.String => [request.Input.GetString()!],
            JsonValueKind.Array when request.Input.EnumerateArray().All(item => item.ValueKind == JsonValueKind.String)
                => request.Input.EnumerateArray().Select(item => item.GetString()!).ToArray(),
            _ => throw new ProviderRequestException("Nomic requires text strings, not token IDs.")
        };
        if (inputs.Length == 0) throw new ProviderRequestException("Nomic requires at least one input string.");

        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var payload = NativeMediaOptions.Read(Id, request.AdditionalProperties, EmbeddingControls);
        var image = request.Model is "nomic-embed-vision-v1" or "nomic-embed-vision-v1.5";
        JsonElement body;
        Dictionary<string, string?> upstream;
        if (image)
        {
            if (request.Dimensions is not null) throw new ProviderRequestException("Nomic image embeddings do not support dimensions.");
            var inline = inputs[0].StartsWith("data:", StringComparison.OrdinalIgnoreCase);
            if (inputs.Any(input => input.StartsWith("data:", StringComparison.OrdinalIgnoreCase) != inline))
                throw new ProviderRequestException("Nomic image embeddings require either image URLs or inline images, not both.");
            var fields = new List<KeyValuePair<string, string>> { new("model", request.Model) };
            foreach (var (name, value) in payload)
            {
                if (value.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in value.EnumerateArray()) fields.Add(new(name, FormValue(item)));
                }
                else fields.Add(new(name, FormValue(value)));
            }
            HttpContent form;
            if (inline)
            {
                var images = inputs.Select(ReadImage).ToArray();
                var multipart = new MultipartFormDataContent();
                foreach (var (name, value) in fields) multipart.Add(new StringContent(value), name);
                foreach (var (bytes, mediaType) in images)
                {
                    var content = new ByteArrayContent(bytes);
                    content.Headers.ContentType = new(mediaType);
                    multipart.Add(content, "images", $"image.{mediaType[6..]}");
                }
                form = multipart;
            }
            else
            {
                if (inputs.Any(input => !Uri.TryCreate(input, UriKind.Absolute, out var url)
                    || url.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(url.UserInfo)))
                    throw new ProviderRequestException("Nomic image embeddings require HTTP(S) image URLs or inline images.");
                foreach (var input in inputs) fields.Add(new("urls", input));
                form = new FormUrlEncodedContent(fields);
            }
            using var ownedForm = form;
            using var response = await SendAsync(client, HttpMethod.Post, "v1/embedding/image", form, "Bearer", key, headers, ct);
            body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
            upstream = NativeHttp.SafeResponseMetadataHeaders(response).ToDictionary(x => x.Key, x => (string?)x.Value);
        }
        else
        {
            NativeMediaOptions.Set(payload, "model", request.Model);
            NativeMediaOptions.Set(payload, "texts", inputs);
            if (request.Dimensions is { } dimensions) NativeMediaOptions.Set(payload, "dimensionality", dimensions);
            (body, upstream) = await NativeHttp.PostJsonAsync(client, "v1/embedding/text", payload,
                h => h.Authorization = new("Bearer", key), headers, Json, ct);
        }
        var vectors = Property(body, "embeddings");
        if (vectors.ValueKind != JsonValueKind.Array || vectors.GetArrayLength() != inputs.Length)
            throw new JsonException("Nomic did not return one embedding per input.");
        var data = vectors.EnumerateArray().Select((vector, index) => new OpenAIEmbeddingData
        {
            Index = index, Embedding = ReadVector(vector, encoding == "base64")
        }).ToArray();
        var usage = Property(body, "usage");
        return (new() { Model = String(body, "model") ?? request.Model, Data = data,
            Usage = usage.ValueKind == JsonValueKind.Object ? usage.Deserialize<OpenAIEmbeddingUsage>(Json)! : new() },
            image ? NativeMediaOptions.SafeMediaResult(body, key, inputs) : body, NativeHttp.SafeResponseMetadataHeaders(upstream));
    }

    private static (byte[] Bytes, string MediaType) ReadImage(string input)
    {
        var comma = input.IndexOf(',');
        var mediaType = comma < 0 ? "" : input[..comma].ToLowerInvariant() switch
        {
            "data:image/png;base64" => "image/png",
            "data:image/jpeg;base64" => "image/jpeg",
            "data:image/webp;base64" => "image/webp",
            _ => ""
        };
        if (mediaType.Length == 0) throw new ProviderRequestException("Nomic inline images must be base64 PNG, JPEG, or WebP data URLs.");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(input[(comma + 1)..]); }
        catch (FormatException) { throw new ProviderRequestException("Nomic inline image data must be valid base64."); }
        if (bytes.Length == 0) throw new ProviderRequestException("Nomic inline images must not be empty.");
        return (bytes, mediaType);
    }

    private static string FormValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString()!,
        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
        _ => throw new ProviderRequestException("Nomic image options must be scalar values or arrays of scalar values.")
    };

    private static JsonElement ReadVector(JsonElement vector, bool base64)
    {
        if (vector.ValueKind != JsonValueKind.Array || vector.GetArrayLength() == 0)
            throw new JsonException("Nomic returned an empty or invalid embedding vector.");
        var bytes = base64 ? new byte[checked(vector.GetArrayLength() * sizeof(float))] : null;
        var offset = 0;
        foreach (var component in vector.EnumerateArray())
        {
            if (component.ValueKind != JsonValueKind.Number || !component.TryGetSingle(out var value) || !float.IsFinite(value))
                throw new JsonException("Nomic returned a non-finite or invalid embedding component.");
            if (bytes is null) continue;
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(offset), value);
            offset += sizeof(float);
        }
        return bytes is null ? vector : JsonSerializer.SerializeToElement(Convert.ToBase64String(bytes));
    }
}
