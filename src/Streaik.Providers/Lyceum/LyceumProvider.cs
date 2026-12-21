using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Lyceum;

public static class LyceumRegistration
{
    public static IServiceCollection AddLyceum(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, LyceumProvider.Id, "https://api.lyceum.technology/api/v2/external/");
        services.AddHttpClient(LyceumProvider.Id, client => client.Timeout = TimeSpan.FromMinutes(5))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        PublicMediaDelivery.AddClient(services, LyceumProvider.Assets);
        services.AddDataProtection();
        return services.AddProvider<LyceumProvider>(LyceumProvider.Id);
    }
}

internal sealed partial class LyceumProvider(IHttpClientFactory clients, IProviderCredentials credentials, IDataProtectionProvider protection)
    : CompatibleChatProvider(clients, credentials, Id, "serverless/"), INativeChatOptionsProvider,
      IImageModelRoutingProvider, IStreamingImagesProvider, IVideoProvider
{
    internal const string Id = "lyceum";
    internal const string Assets = "lyceum-assets";
    protected override bool AcceptChatOptionEnvelopes => true;
    bool INativeChatOptionsProvider.UsesScopedChatOptions => true;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (model.Type is null or "model") model.Type = "language";
            yield return model;
        }
        await foreach (var image in MediaModelsAsync("images/models", "image", ct)) yield return image;
        await foreach (var video in MediaModelsAsync("videos/models", "video", ct)) yield return video;
    }

    private async IAsyncEnumerable<Model> MediaModelsAsync(string path, string type, [EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        using var client = CreateClient();
        var result = await NativeHttp.GetAsync<JsonElement>(client, path, Bearer(ApiKey()), ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in Array(result.ValueKind == JsonValueKind.Array ? result : Property(result, "data")))
        {
            var model = String(item, "id") ?? String(item, "model");
            if (string.IsNullOrWhiteSpace(model) || !seen.Add(model)) continue;
            yield return new() { Id = model, Name = String(item, "name") ?? model, Description = String(item, "description"),
                Type = type, OwnedBy = String(item, "owned_by") ?? "Lyceum" };
        }
    }

    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct)
    {
        await foreach (var item in MediaModelsAsync("images/models", "image", ct))
            if (item.Id == model) return true;
        return false;
    }
}
