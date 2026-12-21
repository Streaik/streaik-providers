using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class SyntheticRegistration
{
    public static IServiceCollection AddSynthetic(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SyntheticProvider.Id, "https://api.synthetic.new/");
        return services.AddProvider<SyntheticProvider>(SyntheticProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class SyntheticProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, "openai/v1/"), IMessagesProvider
{
    internal const string Id = "synthetic";
    private const string EmbeddingModel = "hf:nomic-ai/nomic-embed-text-v1.5";
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, messagesPath: "anthropic/v1/messages",
        defaultAnthropicVersion: "2023-06-01", providerOptionsEnvelope: true, legacyMetadata: true);

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamMessageAsync(request, headers, ct);

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);

    protected override Dictionary<string, JsonElement> EmbeddingPayload(OpenAIEmbeddingRequest request)
        => NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);

    protected override JsonElement EmbeddingMetadataBody(JsonElement body) => NativeMediaOptions.SafeResult(body, ApiKey());

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { Length: > 0 } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = CreateClient();
        var root = await NativeHttp.GetAsync<JsonElement>(client, "v1/models", Bearer(key), ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in Array(Property(root, "data")))
        {
            if (String(item, "id") is not { Length: > 0 } id || Property(item, "active").ValueKind == JsonValueKind.False || !seen.Add(id)) continue;
            yield return new()
            {
                Id = id, Name = String(item, "name") ?? id, Type = id == EmbeddingModel ? "embedding" : "language",
                OwnedBy = String(item, "hugging_face_id") ?? String(item, "owned_by") ?? "Synthetic",
                Created = ProviderModelJson.ReadCreated(item), Description = String(item, "description"),
                ContextWindow = ReadContextWindow(item), MaxTokens = ProviderModelJson.ReadInt32(item, "max_output_length"),
                Pricing = Pricing(item)
            };
        }
        if (seen.Add(EmbeddingModel))
            yield return new() { Id = EmbeddingModel, Name = "nomic-embed-text-v1.5", Type = "embedding", OwnedBy = "Synthetic" };
    }

    protected override ModelPricing? Pricing(JsonElement model)
    {
        var pricing = Property(model, "pricing");
        return Rate(Property(pricing, "prompt")) is > 0 and var input && Rate(Property(pricing, "completion")) is > 0 and var output
            ? new() { Input = input, Output = output } : null;

        static decimal? Rate(JsonElement value) => value.ValueKind == JsonValueKind.String
            && decimal.TryParse(value.GetString()?.Trim().TrimStart('$'), NumberStyles.Float, CultureInfo.InvariantCulture, out var rate)
            ? rate : ProviderPrices.TokenPrice(value);
    }
}
