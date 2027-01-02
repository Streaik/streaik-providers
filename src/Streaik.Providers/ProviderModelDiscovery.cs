using System.Text.Json;
using Streaik.Catalog;

namespace Streaik.Providers;

internal sealed record ProviderModelDiscovery(string? ExcludeSuffix, string[]? LanguageOnlyIds, LanguageFamily[]? LanguageFamilies)
{
    public static ProviderModelDiscovery Read(string provider) =>
        ProviderCatalog.ReadProvider(provider)?["modelDiscovery"]?.Deserialize<ProviderModelDiscovery>(JsonSerializerOptions.Web)
        ?? throw new InvalidOperationException($"Missing model discovery metadata for {provider}.");

    public bool Excludes(string id) => ExcludeSuffix is { Length: > 0 } suffix && id.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);
    public bool LanguageOnly(string id) => LanguageOnlyIds?.Contains(id, StringComparer.OrdinalIgnoreCase) == true;

    public LanguageFamily? MatchLanguageFamily(string id) => LanguageFamilies?.FirstOrDefault(family =>
        id.StartsWith(family.Id, StringComparison.OrdinalIgnoreCase) &&
        (id.Length == family.Id.Length || id[family.Id.Length] is '-' or '.'));
}

internal sealed record LanguageFamily(string Id, int? ContextWindow);
