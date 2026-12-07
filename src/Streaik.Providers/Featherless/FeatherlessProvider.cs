using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class FeatherlessRegistration
{
    public static IServiceCollection AddFeatherless(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, FeatherlessProvider.Id, "https://api.featherless.ai/v1/");
        return services.AddProvider<FeatherlessProvider>(FeatherlessProvider.Id);
    }
}

internal sealed partial class FeatherlessProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IChatAudioRoutingProvider
{
    internal const string Id = "featherless";

    public bool IsSpeechModel(string model) => model.Contains("tts", StringComparison.OrdinalIgnoreCase)
        || model.Contains("orpheus", StringComparison.OrdinalIgnoreCase) || model.Contains("kokoro", StringComparison.OrdinalIgnoreCase);
    public bool IsTranscriptionModel(string model) => false;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        // Featherless publishes a public model directory, but discovery in the gateway is opt-in.
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        using var client = CreateClient();
        var body = await NativeHttp.GetAsync<JsonElement>(client, "models", static _ => { }, ct);
        foreach (var item in Array(Property(body, "data")))
        {
            ct.ThrowIfCancellationRequested();
            if (String(item, "id") is not { Length: > 0 } model) continue;
            var modelClass = String(item, "model_class");
            yield return new()
            {
                Id = model, Name = String(item, "name") ?? model, OwnedBy = String(item, "owned_by") ?? Id,
                Type = String(item, "type") ?? (IsSpeechModel(model) ? "speech" : model.Contains("embed", StringComparison.OrdinalIgnoreCase)
                    ? "embedding" : "language"),
                Description = String(item, "description") ?? modelClass, Created = ProviderModelJson.ReadCreated(item),
                ContextWindow = ReadInt(item, "context_length"), MaxTokens = ReadInt(item, "max_completion_tokens")
            };
        }
    }

    private static int? ReadInt(JsonElement body, string name)
        => Property(body, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) ? number : null;
}
