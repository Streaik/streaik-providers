using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Nataris;

public static class NatarisRegistration
{
    public static IServiceCollection AddNataris(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, NatarisProvider.Id, "https://api.nataris.ai/v1/");
        return services.AddProvider<NatarisProvider>(NatarisProvider.Id);
    }
}

internal sealed class NatarisProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "nataris";
    protected override bool AcceptChatOptionEnvelopes => true;

    protected override void PrepareCompatibleRequest(ChatCompletionOptions request)
    {
        base.PrepareCompatibleRequest(request);
        // Nataris expects flat text. Leave native non-text content intact rather than silently dropping it.
        foreach (var message in request.Messages)
            if (message.Content.Parts is { Count: > 0 } parts && parts.All(part => part is ChatMessageTextPart))
                message.Content = ChatMessageContentExtensions.ToText(message.Content)!;
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { Length: > 0 } key || string.IsNullOrWhiteSpace(key)) yield break;
        var result = await FetchModelsAsync(key, ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in Array(Property(result, "data")))
        {
            ct.ThrowIfCancellationRequested();
            if (String(item, "id") is not { Length: > 0 } id || Property(item, "active").ValueKind == JsonValueKind.False || !seen.Add(id)) continue;
            yield return new Model
            {
                Id = id, Name = String(item, "name") ?? id, Type = "language", OwnedBy = String(item, "owned_by") ?? "Nataris",
                Description = String(item, "description"), Created = ProviderModelJson.ReadCreated(item),
                ContextWindow = Property(item, "contextLength") is { ValueKind: JsonValueKind.Number } context && context.TryGetInt32(out var size) ? size : null
            };
        }
        await foreach (var model in StaticModelListing.ListAsync(Id, key, ct))
            if (seen.Add(model.Id)) yield return model;
    }
}
