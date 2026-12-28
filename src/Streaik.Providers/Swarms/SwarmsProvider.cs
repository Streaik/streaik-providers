using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Swarms;

public static class SwarmsRegistration
{
    public static IServiceCollection AddSwarms(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SwarmsProvider.Id, "https://api.swarms.world/v1/");
        return services.AddProvider<SwarmsProvider>(SwarmsProvider.Id);
    }
}

internal sealed class SwarmsProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "swarms";
    public bool UsesScopedChatOptions => true;
    protected override bool AcceptChatOptionEnvelopes => true;
    protected override Action<HttpRequestHeaders> ChatAuth() => Authenticate(ApiKey());

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { Length: > 0 } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = CreateClient();
        var result = await NativeHttp.GetAsync<JsonElement>(client, "models/available", Authenticate(key), ct);
        var rows = Property(result, "models");
        if (rows.ValueKind == JsonValueKind.Object) rows = Property(rows, "data");
        if (Property(result, "success").ValueKind == JsonValueKind.False || rows.ValueKind != JsonValueKind.Array)
            throw new JsonException("Swarms returned an invalid model catalog.");

        foreach (var row in rows.EnumerateArray())
        {
            var id = row.ValueKind == JsonValueKind.String ? row.GetString()
                : String(row, "id") ?? String(row, "model_name") ?? String(row, "name");
            if (string.IsNullOrWhiteSpace(id) || Property(row, "active").ValueKind == JsonValueKind.False) continue;
            var price = Property(row, "pricing");
            var input = ProviderPrices.TokenPrice(Property(row, "input_price")) ?? ProviderPrices.TokenPrice(Property(price, "input"));
            var output = ProviderPrices.TokenPrice(Property(row, "output_price")) ?? ProviderPrices.TokenPrice(Property(price, "output"));
            yield return new()
            {
                Id = id, Name = String(row, "name") ?? id, OwnedBy = String(row, "owned_by") ?? "Swarms",
                Type = String(row, "type") ?? "language", Description = String(row, "description"), Created = ProviderModelJson.ReadCreated(row),
                ContextWindow = ReadContextWindow(row), MaxTokens = ReadMaxTokens(row) ?? ProviderModelJson.ReadInt32(row, "output_tokens"),
                Pricing = input is >= 0 && output is >= 0 ? new() { Input = input.Value, Output = output.Value } : null
            };
        }
    }

    private static Action<HttpRequestHeaders> Authenticate(string key) => headers => headers.Add("x-api-key", key);
}
