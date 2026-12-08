using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class CortexProviderRegistration
{
    public static IServiceCollection AddCortex(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, CortexProvider.Id, CortexProvider.DefaultBackend);
        return services.AddProvider<CortexProvider>(CortexProvider.Id);
    }
}

internal sealed class CortexProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IChatCompletionsProvider, IModelListingProvider, INativeChatOptionsProvider
{
    internal const string Id = "cortex";
    internal const string DefaultBackend = "https://api.claude.gg/v1/";
    private static readonly Dictionary<string, string> Backends = new(StringComparer.OrdinalIgnoreCase)
    {
        ["api"] = DefaultBackend,
        ["claude"] = "https://claude.gg/v1/",
        ["codex"] = "https://codex.claude.gg/v1/"
    };

    public async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (url, body) = BuildRequest(request, stream: false);
        using var client = clients.CreateClient(Id);
        return await NativeHttp.PostAsync<Dictionary<string, JsonElement>, ChatCompletion>(client, url, body,
            NativeHttp.Bearer(RequiredKey(credentials, Id)), headers, Json, ct);
    }

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var (url, body) = BuildRequest(request, stream: true);
        using var client = clients.CreateClient(Id);
        await foreach (var update in NativeHttp.StreamAsync<Dictionary<string, JsonElement>, ChatCompletionUpdate>(client, url, body,
            NativeHttp.Bearer(RequiredKey(credentials, Id)), headers, Json, _ => false, ct)) yield return update;
    }

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var auth = NativeHttp.Bearer(key);
        var catalogs = await Task.WhenAll(Backends.Select(async backend => (backend.Key,
            Body: await NativeHttp.GetAsync<JsonElement>(client, backend.Value + "models", auth, ct))));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (backend, catalog) in catalogs)
        foreach (var item in Array(Property(catalog, "data")))
        {
            if (String(item, "id") is not { } model || string.IsNullOrWhiteSpace(model)) continue;
            var id = $"{backend}/{model}";
            if (!seen.Add(id)) continue;
            yield return new Model { Id = id, Name = String(item, "name") ?? model, OwnedBy = String(item, "owned_by") ?? Id,
                Type = "language", Description = String(item, "description"), Created = ProviderModelJson.ReadCreated(item),
                ContextWindow = Property(item, "context_length") is { ValueKind: JsonValueKind.Number } length && length.TryGetInt32(out var size)
                    ? size : null };
        }
    }

    private static (string Url, Dictionary<string, JsonElement> Body) BuildRequest(ChatCompletionOptions request, bool stream)
    {
        var model = request.Model?.Trim() ?? "";
        var endpoint = DefaultBackend;
        var slash = model.IndexOf('/');
        if (slash > 0 && Backends.TryGetValue(model[..slash], out var backend))
        {
            endpoint = backend;
            model = model[(slash + 1)..].Trim();
        }
        if (model.Length == 0) throw new ProviderRequestException("Cortex requires a model ID.");
        var body = NativeOptionsPayload.Build(request, Id, Json, stream);
        body["model"] = JsonSerializer.SerializeToElement(model);
        if (request.Store == false) body.Remove("store");
        return (endpoint + "chat/completions", body);
    }
}
