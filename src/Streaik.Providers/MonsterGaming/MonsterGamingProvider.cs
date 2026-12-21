using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.MonsterGaming;

public static class MonsterGamingRegistration
{
    public static IServiceCollection AddMonsterGaming(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, MonsterGamingProvider.Id, "https://api.monstergaming.ai/v1/");
        return services.AddProvider<MonsterGamingProvider>(MonsterGamingProvider.Id);
    }
}

internal sealed class MonsterGamingProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "monstergaming";
    protected override bool AcceptChatOptionEnvelopes => true;
    bool INativeChatOptionsProvider.UsesScopedChatOptions => true;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (model.Type is null or "model") model.Type = "language";
            yield return model;
        }
    }

    protected override ModelPricing? Pricing(JsonElement model)
    {
        var pricing = Property(model, "pricing");
        var input = ProviderPrices.TokenPrice(Property(pricing, "input_per_1m"));
        var output = ProviderPrices.TokenPrice(Property(pricing, "output_per_1m"));
        return input is >= 0 && output is >= 0 ? new() { Input = input.Value / 1_000_000m, Output = output.Value / 1_000_000m } : null;
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        PrepareCompatibleRequest(request);
        await foreach (var part in NativeHttp.StreamAsync<object, ChatCompletionUpdate>(client, "stream", BuildCompatiblePayload(request, true),
            ChatAuth(), headers, Json, _ => false, ct))
            yield return part;
    }
}
