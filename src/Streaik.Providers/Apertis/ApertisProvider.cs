using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeHttp;

namespace Streaik.Providers;

public static class ApertisRegistration
{
    public static IServiceCollection AddApertis(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ApertisProvider.Id, "https://api.apertis.ai/");
        PublicMediaDelivery.AddClient(services, ApertisProvider.Delivery);
        return services.AddProvider<ApertisProvider>(ApertisProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class ApertisProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, "v1/"), IResponsesProvider, IMessagesProvider
{
    internal const string Id = "apertis";
    internal const string Delivery = "apertis-delivery";
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, prefix: "v1/");

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(request, headers, ct);
    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamResponseAsync(request, headers, ct);
    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateMessageAsync(request, headers, ct);
    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamMessageAsync(request, headers, ct);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { Length: > 0 } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = CreateClient();
        var root = await GetAsync<JsonElement>(client, "v1/models", Bearer(key), ct);
        var models = root.ValueKind == JsonValueKind.Array ? root : Property(root, "data");
        if (models.ValueKind != JsonValueKind.Array) throw new JsonException("Missing Apertis model list.");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var web = new List<Model>();
        foreach (var item in models.EnumerateArray())
        {
            var model = String(item, "id");
            if (string.IsNullOrWhiteSpace(model) || !seen.Add(model)) continue;
            var owner = String(item, "owned_by") ?? "Apertis";
            var name = String(item, "name") ?? model;
            var type = String(item, "type") ?? Classify(model);
            if (UnavailableModel(model, type)) continue;
            yield return new() { Id = model, Name = name, OwnedBy = owner, Type = type,
                Created = ProviderModelJson.ReadCreated(item), Description = String(item, "description") };
            if (type == "language" && !model.EndsWith(":free", StringComparison.OrdinalIgnoreCase) && !model.EndsWith(":web", StringComparison.OrdinalIgnoreCase))
                web.Add(new() { Id = $"{model}:web", Name = $"{name} Web Search", OwnedBy = owner, Type = type });
        }
        await foreach (var model in StaticModelListing.ListAsync(Id, key, ct))
            if (!UnavailableModel(model.Id, model.Type) && seen.Add(model.Id)) yield return model;
        foreach (var model in web) if (seen.Add(model.Id)) yield return model;
    }

    private static bool UnavailableModel(string model, string? type)
        => type is not null && (type.Equals("video", StringComparison.OrdinalIgnoreCase) || type.Equals("rerank", StringComparison.OrdinalIgnoreCase))
            || Classify(model) is "video" or "rerank";

    private static string Classify(string model)
    {
        var name = model[(model.LastIndexOf('/') + 1)..].ToLowerInvariant();
        if (name.Contains("embed") || name.StartsWith("jina-clip") || name.StartsWith("jina-colbert")) return "embedding";
        if (name.Contains("rerank")) return "rerank";
        if (name.StartsWith("veo")) return "video";
        if (IsImage(name)) return "image";
        if (name.Contains("whisper") || name.Contains("transcribe") || model.EndsWith("/translate", StringComparison.OrdinalIgnoreCase)) return "transcription";
        if (name.Contains("tts")) return "speech";
        return "language";
    }
}
