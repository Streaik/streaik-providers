using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.Catalog;
using Streaik.OpenAI.Models;

namespace Streaik.Providers;

internal static class StaticModelListing
{
    public static async IAsyncEnumerable<Model> ListAsync(string providerId, string? apiKey, [EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(apiKey)) yield break;
        await Task.CompletedTask;
        foreach (var model in Read(providerId, ct)) yield return model;
    }

    // The catalog supplies verified capabilities, never availability. Only the authenticated
    // upstream list can make a model visible, including when a key is restricted.
    internal static async IAsyncEnumerable<Model> IntersectAsync(string providerId, IAsyncEnumerable<Model> discovered,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var mappings = Read(providerId, ct).ToLookup(model => model.Id, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var item in discovered.WithCancellation(ct))
        {
            if (!seen.Add(item.Id)) continue;
            foreach (var model in mappings[item.Id])
            {
                model.Created = item.Created ?? model.Created;
                model.ContextWindow = item.ContextWindow ?? model.ContextWindow;
                model.MaxTokens = item.MaxTokens ?? model.MaxTokens;
                yield return model;
            }
        }
    }

    internal static IEnumerable<Model> Read(string providerId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var list = ProviderCatalog.ReadModels(providerId)?.Deserialize<ModelResponse>(MediaHttp.Json)
            ?? throw new InvalidOperationException($"Missing model catalog for '{providerId}'.");
        var prefix = $"{providerId}/";
        foreach (var model in list.Data)
        {
            ct.ThrowIfCancellationRequested();
            if (!model.Id.StartsWith(prefix, StringComparison.Ordinal) || model.Id.Length == prefix.Length)
                throw new InvalidOperationException($"Invalid model ID in the '{providerId}' catalog.");
            model.Id = model.Id[prefix.Length..];
            yield return model;
        }
    }
}
