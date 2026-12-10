using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Haimaker;

public static class HaimakerProviderRegistration
{
    public static IServiceCollection AddHaimaker(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, HaimakerProvider.Id, "https://api.haimaker.ai/");
        services.AddMemoryCache();
        return services.AddProvider<HaimakerProvider>(HaimakerProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class HaimakerProvider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : CompatibleTextProvider(clients, credentials, Id, "messages", "v1/")
{
    internal const string Id = "haimaker";

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var item in Array(await ModelHubAsync(ct)))
        {
            ct.ThrowIfCancellationRequested();
            if (String(item, "model_group") is not { } id || string.IsNullOrWhiteSpace(id)) continue;
            var input = ProviderPrices.TokenPrice(Property(item, "input_cost_per_token"));
            var output = ProviderPrices.TokenPrice(Property(item, "output_cost_per_token"));
            yield return new Model
            {
                Id = id, Name = id, Type = "language",
                OwnedBy = Array(Property(item, "providers")).FirstOrDefault(x => x.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(x.GetString()))
                    is { ValueKind: JsonValueKind.String } owner ? owner.GetString()! : Id,
                ContextWindow = ReadLimit(item, "max_input_tokens"), MaxTokens = ReadLimit(item, "max_output_tokens"),
                Pricing = input is null && output is null ? null : new() { Input = input ?? 0, Output = output ?? 0 }
            };
        }
    }

    internal async Task<bool> UsesResponsesForChatAsync(string model, CancellationToken ct)
    {
        try
        {
            return Array(await ModelHubAsync(ct)).Any(item => string.Equals(String(item, "model_group"), model, StringComparison.OrdinalIgnoreCase)
                && string.Equals(String(item, "mode"), "responses", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or IOException or OperationCanceledException)
        {
            return false; // Discovery is advisory for translated Chat; native protocol routes never depend on it.
        }
    }

    private Task<JsonElement> ModelHubAsync(CancellationToken ct)
        // The hub is public and the request never carries a provider key, so all scopes can share it.
        => cache.GetOrCreateAsync("haimaker:public-model-hub", async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(15);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            using var client = CreateClient();
            var hub = await NativeHttp.GetAsync<JsonElement>(client, "public/model_hub", _ => { }, timeout.Token);
            if (hub.ValueKind != JsonValueKind.Array) throw new JsonException("Expected a Haimaker model hub array.");
            return hub;
        });

    private static int? ReadLimit(JsonElement item, string field)
        => Property(item, field) is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out var limit)
            && limit is >= 0 and <= int.MaxValue ? Convert.ToInt32(limit) : null;
}
