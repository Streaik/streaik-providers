using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.ClawLite;

public static class ClawLiteRegistration
{
    public static IServiceCollection AddClawLite(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ClawLiteProvider.Id, "https://clawlite.ai/api/");
        return services.AddProvider<ClawLiteProvider>(ClawLiteProvider.Id);
    }
}

internal sealed class ClawLiteProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id, "v1/"), INativeChatOptionsProvider
{
    internal const string Id = "clawlite";

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        // Discovery is public upstream; the gateway still controls whether the provider appears.
        using var client = CreateClient();
        var root = await NativeHttp.GetAsync<JsonElement>(client, "models", _ => { }, ct);
        if (Property(root, "models") is not { ValueKind: JsonValueKind.Array } models)
            throw new JsonException("ClawLite did not return a model list.");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in models.EnumerateArray())
        {
            if (String(item, "id") is not { Length: > 0 } id || !seen.Add(id)) continue;
            var input = Price(item, "inputPer1M");
            var output = Price(item, "outputPer1M");
            yield return new Model
            {
                Id = id, Name = String(item, "name") ?? id, OwnedBy = String(item, "provider") ?? Id, Type = "language",
                ContextWindow = Property(item, "contextWindow") is { ValueKind: JsonValueKind.Number } size
                    && size.TryGetInt32(out var context) ? context : null,
                Pricing = input >= 0 && output >= 0 ? new ModelPricing { Input = input.Value / 1_000_000m, Output = output.Value / 1_000_000m } : null
            };
        }
    }

    private static decimal? Price(JsonElement item, string field) => Property(item, field) switch
    {
        { ValueKind: JsonValueKind.Number } number when number.TryGetDecimal(out var value) => value,
        { ValueKind: JsonValueKind.String } text when decimal.TryParse(text.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) => value,
        _ => null
    };
}
