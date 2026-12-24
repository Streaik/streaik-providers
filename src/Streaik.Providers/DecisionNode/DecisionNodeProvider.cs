using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.DecisionNode;

public static class DecisionNodeRegistration
{
    public static IServiceCollection AddDecisionNode(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, DecisionNodeProvider.Id, "https://api.decisionnode.com/");
        return services.AddProvider<DecisionNodeProvider>(DecisionNodeProvider.Id, "X-Request-Id");
    }
}

internal sealed class DecisionNodeProvider(IHttpClientFactory clients, IProviderCredentials credentials) : IModelListingProvider, IDecisionsProvider
{
    internal const string Id = "decisionnode";

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        using var request = new HttpRequestMessage(HttpMethod.Get, "v1/models");
        NativeHttp.Bearer(key)(request.Headers);
        using var response = await NativeHttp.SendAsync(client, request, ct, KeyedDecisions.DecisionNodeError, KeyedDecisions.DecisionNodeErrorCode);
        var catalog = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        if (Property(catalog, "models") is not { ValueKind: JsonValueKind.Array } models)
            throw new JsonException("DecisionNode did not return a model catalog.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in models.EnumerateArray())
        {
            var name = String(item, "name");
            // Fine-tunes from the workspace catalog aren't served on System One.
            if (Property(item, "fine_tuned").ValueKind == JsonValueKind.True || string.IsNullOrWhiteSpace(name)
                || !IsHosted(name, String(item, "alias")) || !seen.Add(name)) continue;

            var context = Property(item, "context_tokens");
            yield return new() { Id = name, Name = String(item, "display_name") ?? name, OwnedBy = Id, Type = "decision",
                Description = String(item, "description"),
                ContextWindow = context.ValueKind == JsonValueKind.Number && context.TryGetInt32(out var count) && count > 0 ? count : null,
                Created = DateTimeOffset.TryParseExact(String(item, "release_date"), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var date) ? date.ToUnixTimeSeconds() : null };
        }
    }

    private static bool IsHosted(string name, string? alias)
        => name is "decisionnode" or "decisionnode-flash" || alias is "decisionnode" or "decisionnode-flash" && !name.Contains('@');

    public async Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        return await KeyedDecisions.SendAsync(client, Id, RequiredKey(credentials, Id), request, headers, ct, decisionNode: true);
    }

    public async Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        return await KeyedDecisions.SendSystemOneAsync(client, Id, RequiredKey(credentials, Id), request, headers, ct, decisionNode: true);
    }
}
