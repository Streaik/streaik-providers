using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class AmazonBedrockRegistration
{
    public static IServiceCollection AddAmazonBedrock(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, AmazonBedrockProvider.Id, (sp, client) =>
            client.BaseAddress = Address(sp, "bedrock-runtime"));
        ProviderServiceCollectionExtensions.AddClient(services, AmazonBedrockProvider.CatalogClient, (sp, client) =>
            client.BaseAddress = Address(sp, "bedrock"));
        return services.AddProvider<AmazonBedrockProvider>(AmazonBedrockProvider.Id);
    }

    private static Uri Address(IServiceProvider services, string service)
    {
        var config = services.GetRequiredService<IConfiguration>();
        var supplied = services.RequestSetting(AmazonBedrockProvider.Id, "Region");
        var region = supplied?.ToLowerInvariant() ?? config["Providers:amazonbedrock:Region"] ?? config["Providers:amazonbedrock:Endpoint"]
            ?? config["AWS_REGION"] ?? config["AWS_DEFAULT_REGION"] ?? "us-east-1";
        if (region.Length > 40 || !Regex.IsMatch(region, @"\A[a-z]{2}(?:-[a-z0-9]+)+-[0-9]+\z", RegexOptions.CultureInvariant))
            throw supplied is null ? new InvalidOperationException("Amazon Bedrock requires a valid AWS region.")
                : new ProviderRequestException("Amazon Bedrock requires a valid AWS Region.");
        var suffix = region.StartsWith("cn-", StringComparison.Ordinal) ? "amazonaws.com.cn" : "amazonaws.com";
        return new Uri($"https://{service}.{region}.{suffix}/");
    }
}

internal sealed class AmazonBedrockProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id, "openai/v1/"), INativeChatOptionsProvider
{
    internal const string Id = "amazonbedrock";
    internal const string CatalogClient = "amazonbedrock-catalog";

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = CreateClient(CatalogClient);
        var root = await NativeHttp.GetAsync<JsonElement>(client, "foundation-models", Bearer(key), ct);
        foreach (var row in Array(Property(root, "modelSummaries")))
        {
            if (String(row, "modelId") is not { Length: > 0 } id) continue;
            var modalities = Array(Property(row, "outputModalities"));
            yield return new Model
            {
                Id = id, Name = String(row, "modelName") ?? id, OwnedBy = String(row, "providerName") ?? Id,
                Type = !modalities.Any() || modalities.Any(x => x.ValueKind == JsonValueKind.String && x.GetString() == "TEXT")
                    ? "language" : "other"
            };
        }
    }
}
