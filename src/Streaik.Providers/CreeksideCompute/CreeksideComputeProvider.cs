using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class CreeksideComputeProviderRegistration
{
    public static IServiceCollection AddCreeksideCompute(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, CreeksideComputeProvider.Id, "https://api.creeksidecompute.ai/v1/");
        return services.AddProvider<CreeksideComputeProvider>(CreeksideComputeProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class CreeksideComputeProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleTextProvider(clients, credentials, Id, "messages")
{
    internal const string Id = "creeksidecompute";

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { Length: > 0 } key || string.IsNullOrWhiteSpace(key)) yield break;
        var root = await FetchModelsAsync(key, ct);
        const string prefix = Id + "/";
        foreach (var row in Array(Property(root, "data")))
        {
            if (String(row, "id") is not { } model) continue;
            while (model.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) model = model[prefix.Length..];
            if (string.IsNullOrWhiteSpace(model)) continue;
            yield return new Model
            {
                Id = model, Name = String(row, "name") ?? model, Type = "language",
                OwnedBy = String(row, "owned_by") ?? Id, Description = String(row, "description"),
                Created = ProviderModelJson.ReadCreated(row), ContextWindow = Int(row, "context_window") ?? Int(row, "context_length"),
                MaxTokens = Int(row, "max_output_tokens") ?? Int(row, "max_tokens")
            };
        }

        static int? Int(JsonElement row, string name)
            => Property(row, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) ? number : null;
    }

    protected override void PrepareCompatibleRequest(ChatCompletionOptions request)
    {
        if (request.Stream == true) request.StreamOptions ??= new() { IncludeUsage = true };
    }
}
