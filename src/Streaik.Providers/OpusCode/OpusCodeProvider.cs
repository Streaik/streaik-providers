using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.OpusCode;

public static class OpusCodeRegistration
{
    public static IServiceCollection AddOpusCode(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, OpusCodeProvider.Id, "https://claude.opuscode.pro/api/v1/");
        return services.AddProvider<OpusCodeProvider>(OpusCodeProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class OpusCodeProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IMessagesProvider, IModelListingProvider, INativeChatOptionsProvider
{
    internal const string Id = "opuscode";
    private readonly BearerTextEndpoints _messages = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01",
        providerOptionsEnvelope: true, legacyMetadata: true,
        scopedMessageOverrides: new HashSet<string>(StringComparer.Ordinal) { "thinking", "output_config" });

    public bool UsesScopedChatOptions => true;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id))) yield break;
        using var client = clients.CreateClient(Id);
        // The upstream model catalog does not need the caller's inference credential.
        var catalog = await NativeHttp.GetAsync<JsonElement>(client, "models", static _ => { }, ct);
        foreach (var row in Array(Property(catalog, "data")))
        {
            var model = String(row, "id");
            if (string.IsNullOrWhiteSpace(model) || Property(row, "active").ValueKind == JsonValueKind.False) continue;
            yield return new() { Id = model, Name = String(row, "display_name") ?? model, OwnedBy = String(row, "owned_by") ?? Id,
                Type = "language", Description = String(row, "description"), Created = ProviderModelJson.ReadCreated(row) };
        }
    }

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _messages.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _messages.StreamMessageAsync(request, headers, ct);
}
