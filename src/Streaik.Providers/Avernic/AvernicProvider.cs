using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;

namespace Streaik.Providers;

public static class AvernicRegistration
{
    public static IServiceCollection AddAvernic(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, AvernicProvider.Id, "https://api.avernic.com/v1/");
        return services.AddProvider<AvernicProvider>(AvernicProvider.Id);
    }
}

internal sealed class AvernicProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, "")
{
    internal const string Id = "avernic";
    private const string Prefix = Id + "/";

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        // The native namespace is also the routing prefix the Gateway adds to every listing.
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (!model.Id.StartsWith(Prefix, StringComparison.Ordinal) || model.Id.Length == Prefix.Length) continue;
            model.Id = model.Id[Prefix.Length..];
            if (model.Type is "model" or "chat")
                model.Type = model.Id.StartsWith("embed-", StringComparison.Ordinal) ? "embedding" : "language";
            yield return model;
        }
    }

    private static Dictionary<string, JsonElement> NativeModel(Dictionary<string, JsonElement> body, string model)
    {
        body["model"] = JsonSerializer.SerializeToElement(model.StartsWith(Prefix, StringComparison.Ordinal) ? model : Prefix + model);
        return body;
    }

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => NativeModel(base.ChatPayload(request, stream), request.Model);

    protected override Dictionary<string, JsonElement> EmbeddingPayload(OpenAIEmbeddingRequest request)
        => NativeModel(base.EmbeddingPayload(request), request.Model);
}
