using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;

namespace Streaik.Providers.AbacusAI;

public static class AbacusAIProviderRegistration
{
    public static IServiceCollection AddAbacusAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, AbacusAIProvider.Id, "https://routellm.abacus.ai/v1/");
        PublicMediaDelivery.AddClient(services, AbacusAIProvider.AssetClient);
        return services.AddProvider<AbacusAIProvider>(AbacusAIProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class AbacusAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleTextProvider(clients, credentials, Id, "messages")
{
    internal const string Id = "abacusai";
    internal const string AssetClient = "abacusai-assets";

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        var known = new Dictionary<string, (string Owner, string Description)>(StringComparer.Ordinal)
        {
            ["gpt-6-luna"] = ("OpenAI", "Native Abacus.AI Decisions model. Supports text and inline images."),
            ["jev-latest"] = ("TypeSafe", "TypeSafe Jev model for text-only typed Decisions.")
        };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (!seen.Add(model.Id)) continue;
            if (known.Remove(model.Id, out var decision))
            {
                model.Type = "decision";
                model.Name = model.Id;
                model.Description ??= decision.Description;
            }
            else if (model.Type is null or "model") model.Type = ModelType(model.Id);
            yield return model;
        }
        foreach (var (id, model) in known)
        {
            ct.ThrowIfCancellationRequested();
            yield return new() { Id = id, Name = id, OwnedBy = model.Owner, Description = model.Description, Type = "decision" };
        }
    }

    private static string ModelType(string id)
    {
        var name = id.ToLowerInvariant();
        if (name.Contains("embedding", StringComparison.Ordinal)) return "embedding";
        if (name.Contains("transcrib", StringComparison.Ordinal) || name.StartsWith("whisper", StringComparison.Ordinal)) return "transcription";
        if (name.Contains("tts", StringComparison.Ordinal)) return "speech";
        if (name.Contains("audio", StringComparison.Ordinal)) return "audio";
        return IsImageName(name) ? "image" : "language";
    }

    private static bool IsImageName(string model) => model.Contains("image", StringComparison.Ordinal)
        || model.StartsWith("flux", StringComparison.Ordinal) || model.StartsWith("dall-e", StringComparison.Ordinal)
        || model.StartsWith("imagen", StringComparison.Ordinal) || model is "midjourney" or "imagine_art" or "magnific";
}
