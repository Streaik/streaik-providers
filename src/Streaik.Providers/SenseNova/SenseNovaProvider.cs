using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.SenseNova;

public static class SenseNovaProviderRegistration
{
    public static IServiceCollection AddSenseNova(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SenseNovaProvider.Id, "https://token.sensenova.cn/v1/");
        PublicMediaDelivery.AddClient(services, SenseNovaProvider.Assets);
        return services.AddProvider<SenseNovaProvider>(SenseNovaProvider.Id);
    }
}

internal sealed partial class SenseNovaProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), IImageModelRoutingProvider, INativeChatOptionsProvider
{
    internal const string Id = "sensenova";
    internal const string Assets = "sensenova-assets";
    protected override bool AcceptChatOptionEnvelopes => true;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { Length: > 0 } key || string.IsNullOrWhiteSpace(key)) yield break;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in await FetchModelRowsAsync(key, ct))
        {
            if (String(item, "id") is not { Length: > 0 } id || string.IsNullOrWhiteSpace(id) || ModelType(item) is not { } type
                || Property(item, "active").ValueKind == JsonValueKind.False || !ids.Add(id)) continue;
            var model = item.Deserialize<Model>(Json) ?? throw new JsonException("Invalid SenseNova model.");
            model.Type = type;
            if (string.IsNullOrWhiteSpace(model.Name)) model.Name = id;
            if (string.IsNullOrWhiteSpace(model.OwnedBy)) model.OwnedBy = Id;
            yield return model;
        }
    }

    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct)
        => ConfiguredApiKey() is { Length: > 0 } key && !string.IsNullOrWhiteSpace(key)
            && (await FetchModelRowsAsync(key, ct)).Any(item => String(item, "id") == model
                && Property(item, "active").ValueKind != JsonValueKind.False && ModelType(item) == "image");

    private async Task<JsonElement.ArrayEnumerator> FetchModelRowsAsync(string key, CancellationToken ct)
        => Property(await FetchModelsAsync(key, ct), "data") is { ValueKind: JsonValueKind.Array } models
            ? models.EnumerateArray() : throw new JsonException("SenseNova model response did not contain a data list.");

    private static string? ModelType(JsonElement item)
        => HasModality(item, "output_modalities", "image") ? "image"
            : HasModality(item, "input_modalities", "text") && HasModality(item, "output_modalities", "text") ? "language" : null;

    private static bool HasModality(JsonElement item, string property, string modality)
        => Array(Property(item, property)).Any(value => value.ValueKind == JsonValueKind.String && value.GetString() == modality);
}
