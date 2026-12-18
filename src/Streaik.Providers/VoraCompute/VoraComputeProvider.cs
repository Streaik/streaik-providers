using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class VoraComputeRegistration
{
    public static IServiceCollection AddVoraCompute(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, VoraComputeProvider.Id, "https://api.voracompute.com/v1/");
        return services.AddProvider<VoraComputeProvider>(VoraComputeProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class VoraComputeProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleTextProvider(clients, credentials, Id, "messages", nativeOptionEnvelopes: true)
{
    internal const string Id = "voracompute";
    protected override bool AcceptChatOptionEnvelopes => true;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        using var client = CreateClient();
        var catalog = await NativeHttp.GetAsync<JsonElement>(client, "models", static _ => { }, ct);
        foreach (var item in Array(Property(catalog, "data")))
        {
            if (String(item, "id") is not { Length: > 0 } id || String(item, "type") != "chat") continue;
            yield return new() { Id = id, Name = String(item, "name") ?? id, Type = "language", OwnedBy = "Vora Compute",
                Description = String(item, "description"), Created = ProviderModelJson.ReadCreated(item),
                ContextWindow = ReadInt(item, "context_window"), MaxTokens = ReadInt(item, "max_output_tokens") };
        }
    }

    private static int? ReadInt(JsonElement model, string name)
        => Property(model, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var count) ? count : null;
}
