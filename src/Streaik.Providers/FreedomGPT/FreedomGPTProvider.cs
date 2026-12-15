using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class FreedomGPTProviderRegistration
{
    public static IServiceCollection AddFreedomGPT(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, FreedomGPTProvider.Id, "https://chat.freedomgpt.com/api/v1/");
        PublicMediaDelivery.AddClient(services, FreedomGPTProvider.Assets);
        return services.AddProvider<FreedomGPTProvider>(FreedomGPTProvider.Id);
    }
}

internal sealed partial class FreedomGPTProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider,
        IImageModelRoutingProvider, IStreamingImagesProvider, IVideoProvider
{
    internal const string Id = "freedomgpt";
    internal const string Assets = "freedomgpt-assets";
    private const string ActorModel = "actor-gpt";
    protected override bool AcceptChatOptionEnvelopes => true;

    internal static bool IsVideoModel(string model) => model.Equals(ActorModel, StringComparison.OrdinalIgnoreCase)
        || model.StartsWith(ActorModel + "/", StringComparison.OrdinalIgnoreCase);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ActorModel };
        foreach (var row in Array(await PublicCatalogAsync(client, "models", ct)))
        {
            if (String(row, "model") is not { Length: > 0 } id || !seen.Add(id)) continue;
            yield return new() { Id = id, Name = String(row, "name") ?? id, Type = ModelType(row),
                OwnedBy = String(row, "owned_by") ?? "FreedomGPT", Description = String(row, "description"),
                ContextWindow = ProviderModelJson.ReadInt32(row, "context_length"), Created = ProviderModelJson.ReadCreated(row) };
        }

        yield return ActorEntry(ActorModel, "ActorGPT", "Generate a presenter video. Supply native actorId and voiceId.");
        var actors = await ResourcesAsync(client, "actors", "actorId", ct);
        var voices = await ResourcesAsync(client, "voices", "voiceId", ct);
        foreach (var actor in actors)
        {
            ct.ThrowIfCancellationRequested();
            var id = $"{ActorModel}/{actor.Slug}";
            if (seen.Add(id)) yield return ActorEntry(id, $"ActorGPT — {actor.Name}", "Supply a native voiceId.");
            foreach (var voice in voices)
            {
                var variant = $"{id}/{voice.Slug}";
                if (seen.Add(variant)) yield return ActorEntry(variant, $"ActorGPT — {actor.Name} / {voice.Name}", null, voice: true);
            }
        }
    }

    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct)
    {
        if (IsVideoModel(model) || string.IsNullOrWhiteSpace(ConfiguredApiKey())) return false;
        try
        {
            using var client = CreateClient();
            return Array(await PublicCatalogAsync(client, "models", ct)).Any(row =>
                string.Equals(String(row, "model"), model, StringComparison.OrdinalIgnoreCase) && ModelType(row) == "image");
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException
            || error is OperationCanceledException && !ct.IsCancellationRequested)
        {
            // A public catalog outage should not make the chat transport unavailable.
            return false;
        }
    }

    private static string ModelType(JsonElement row) => String(row, "type")?.Trim().ToLowerInvariant() switch
    {
        "image" => "image",
        null or "text" or "chat" or "llm" => "language",
        _ => "other"
    };

    private static Model ActorEntry(string id, string name, string? description, bool voice = false)
        => new() { Id = id, Name = name, OwnedBy = "FreedomGPT", Type = "video", Description = description,
            Tags = voice ? ["video", "voice"] : ["video"] };

    private static async Task<JsonElement> PublicCatalogAsync(HttpClient client, string path, CancellationToken ct)
    {
        var raw = await NativeHttp.GetAsync<JsonElement>(client, path, _ => { }, ct);
        return raw.ValueKind == JsonValueKind.Array ? raw : throw new JsonException("FreedomGPT returned an invalid catalog.");
    }

    private sealed record Resource(string Id, string Name, string Slug);

    private static async Task<Resource[]> ResourcesAsync(HttpClient client, string collection, string idField, CancellationToken ct)
    {
        var entries = Array(await PublicCatalogAsync(client, $"actor-gpt/{collection}", ct))
            .Select(row => (Id: (String(row, idField) ?? String(row, "id"))?.Trim(), Name: String(row, "name")?.Trim()))
            .Where(row => !string.IsNullOrEmpty(row.Id)).DistinctBy(row => row.Id, StringComparer.OrdinalIgnoreCase)
            .Select(row => new Resource(row.Id!, string.IsNullOrEmpty(row.Name) ? row.Id! : row.Name, Slug(row.Name ?? row.Id!))).ToArray();
        var duplicates = entries.GroupBy(entry => entry.Slug, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return entries.Select(entry => !duplicates.Contains(entry.Slug) ? entry : entry with
        {
            Slug = $"{entry.Slug}-{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(entry.Id)))[..8]}"
        }).ToArray();
    }

    private static string Slug(string name)
    {
        var words = new StringBuilder();
        var separator = false;
        foreach (var character in name.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark) continue;
            if (!char.IsLetterOrDigit(character)) { separator = words.Length > 0; continue; }
            if (separator) words.Append('-');
            words.Append(char.ToLowerInvariant(character));
            separator = false;
        }
        return words.Length == 0 ? "resource" : words.ToString();
    }
}
