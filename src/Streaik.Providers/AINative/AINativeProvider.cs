using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class AINativeProviderRegistration
{
    public static IServiceCollection AddAINative(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, "ainative", "https://api.ainative.studio/");
        return services.AddProvider<AINativeProvider>("ainative");
    }
}

internal sealed class AINativeProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, "ainative", "api/v1/public/"), INativeChatOptionsProvider, IEmbeddingMetadataProvider
{
    private const string Id = "ainative";
    private static readonly HashSet<string> EmbeddingControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "texts", "dimensions", "encoding_format", "user" };

    protected override bool HasPublicCatalog => true;

    protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.GetAsync<JsonElement>(client, "v1/models", static _ => { }, ct);
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await foreach (var model in base.ListModelsAsync(ct))
        {
            ids.Add(model.Id);
            model.Type = "language";
            yield return model;
        }
        foreach (var id in new[] { "bge-m3", "e5-large-v2", "all-mini-lm-l6-v2", "qwen3-embedding-0.6b", "gte-large-en-v1.5" })
        {
            ct.ThrowIfCancellationRequested();
            if (ids.Add(id)) yield return new() { Id = id, Name = id, OwnedBy = Id, Type = "embedding" };
        }
    }

    public async Task<OpenAIEmbeddingResponse> EmbedAsync(OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => (await EmbedWithMetadataAsync(request, headers, ct)).Result;

    public async Task<(OpenAIEmbeddingResponse Result, JsonElement Body, Dictionary<string, string?> Headers)> EmbedWithMetadataAsync(
        OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Dimensions is not null || request.User is not null)
            throw new ProviderRequestException("AINative embeddings do not support dimensions or user.", 422);
        var encoding = request.EncodingFormat?.ToLowerInvariant();
        if (encoding is not (null or "float" or "base64"))
            throw new ProviderRequestException("Expected float or base64 embedding encoding.");
        var texts = request.Input.ValueKind == JsonValueKind.String ? [request.Input] : Array(request.Input).ToArray();
        if (texts.Length == 0 || texts.Any(text => text.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(text.GetString())))
            throw new ProviderRequestException("AINative embeddings require nonempty text strings.");

        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, EmbeddingControls);
        var projectField = options.Keys.FirstOrDefault(name => name.Equals("project_id", StringComparison.OrdinalIgnoreCase));
        if (projectField is null || options[projectField].ValueKind != JsonValueKind.String)
            throw new ProviderRequestException("AINative embeddings require a provider project_id.");
        var project = options[projectField].GetString();
        if (string.IsNullOrEmpty(project) || project.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            throw new ProviderRequestException("Invalid AINative project_id.");
        foreach (var name in options.Keys.Where(name => name.Equals("project_id", StringComparison.OrdinalIgnoreCase)).ToArray())
            options.Remove(name);
        NativeMediaOptions.Set(options, "model", request.Model);
        NativeMediaOptions.Set(options, "texts", texts);

        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, $"api/v1/projects/{project}/embeddings/generate",
            options, h => h.TryAddWithoutValidation("x-api-key", key), headers, Json, ct);
        var vectors = Property(body, "embeddings");
        if (vectors.ValueKind != JsonValueKind.Array || vectors.GetArrayLength() != texts.Length)
            throw new JsonException("AINative did not return one embedding per input.");
        var data = vectors.EnumerateArray().Select((vector, index) =>
        {
            if (vector.ValueKind != JsonValueKind.Array || vector.GetArrayLength() == 0)
                throw new JsonException("AINative returned an invalid embedding.");
            var bytes = encoding == "base64" ? new byte[checked(vector.GetArrayLength() * sizeof(float))] : null;
            var offset = 0;
            foreach (var number in vector.EnumerateArray())
            {
                if (number.ValueKind != JsonValueKind.Number || !number.TryGetSingle(out var value) || !float.IsFinite(value))
                    throw new JsonException("AINative returned an invalid embedding value.");
                if (bytes is not null) BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(offset, sizeof(float)), value);
                offset += sizeof(float);
            }
            return new OpenAIEmbeddingData { Index = index, Embedding = bytes is null ? vector : JsonSerializer.SerializeToElement(Convert.ToBase64String(bytes)) };
        }).ToArray();
        return (new() { Model = String(body, "model") ?? request.Model, Data = data, Usage = new() { PromptTokens = 0, TotalTokens = 0 } },
            NativeMediaOptions.SafeResult(body, key), NativeHttp.SafeResponseMetadataHeaders(upstream));
    }
}
