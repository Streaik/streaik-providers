using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class NeuralRingRegistration
{
    public static IServiceCollection AddNeuralRing(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, NeuralRingProvider.Id, "https://neuralring.eu/api/v1/");
        return services.AddProvider<NeuralRingProvider>(NeuralRingProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class NeuralRingProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), IMessagesProvider, INativeChatOptionsProvider
{
    internal const string Id = "neuralring";
    private readonly BearerTextEndpoints messages = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01",
        providerOptionsEnvelope: true, legacyMetadata: true);

    public bool UsesScopedChatOptions => true;
    protected override bool AcceptChatOptionEnvelopes => true;

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => messages.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => messages.StreamMessageAsync(request, headers, ct);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        var catalog = await FetchModelsAsync(key, ct);
        foreach (var row in Array(Property(catalog, "data")))
        {
            if (String(row, "slug") is not { } slug || string.IsNullOrWhiteSpace(slug)
                || Property(row, "active").ValueKind == JsonValueKind.False) continue;
            var price = Property(row, "pricing");
            var input = ProviderPrices.TokenPrice(Property(price, "input"));
            var output = ProviderPrices.TokenPrice(Property(price, "output"));
            yield return new()
            {
                Id = slug, Type = "language", Name = String(row, "name") ?? slug, Description = String(row, "description"),
                OwnedBy = String(row, "owned_by") ?? Id, Created = ProviderModelJson.ReadCreated(row),
                ContextWindow = Property(row, "contextLength") is { ValueKind: JsonValueKind.Number } context && context.TryGetInt32(out var count)
                    ? count : ReadContextWindow(row),
                Pricing = String(price, "unit") == "per_1m_tokens" && input is >= 0m && output is >= 0m
                    ? new() { Input = input.Value / 1_000_000m, Output = output.Value / 1_000_000m } : null
            };
        }
    }
}
