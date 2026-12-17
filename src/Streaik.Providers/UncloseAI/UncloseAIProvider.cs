using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.UncloseAI;

public static class UncloseAIRegistration
{
    public static IServiceCollection AddUncloseAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, UncloseAIProvider.HermesClient, "https://hermes.ai.unturf.com/v1/");
        ProviderServiceCollectionExtensions.AddClient(services, UncloseAIProvider.QwenClient, "https://qwen.ai.unturf.com/v1/");
        return services.AddProvider<UncloseAIProvider>(UncloseAIProvider.Id);
    }
}

internal sealed class UncloseAIProvider(IHttpClientFactory clients) : IModelListingProvider, IChatCompletionsProvider, INativeChatOptionsProvider
{
    internal const string Id = "uncloseai", HermesClient = "uncloseai-hermes", QwenClient = "uncloseai-qwen";
    private static readonly Action<HttpRequestHeaders> NoAuth = _ => { };
    private static readonly IReadOnlyDictionary<string, string> NoHeaders = new Dictionary<string, string>();

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var catalogs = await Task.WhenAll(ListAsync(HermesClient, "hermes", ct), ListAsync(QwenClient, "qwen", ct));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var model in catalogs.SelectMany(list => list))
            if (seen.Add(model.Id)) yield return model;
    }

    private async Task<Model[]> ListAsync(string clientName, string route, CancellationToken ct)
    {
        using var client = clients.CreateClient(clientName);
        var body = await NativeHttp.GetAsync<JsonElement>(client, "models", NoAuth, ct, Json);
        return Array(Property(body, "data"))
            .Where(item => !string.IsNullOrWhiteSpace(String(item, "id")) && Property(item, "active").ValueKind != JsonValueKind.False)
            .Select(item =>
            {
                var model = String(item, "id")!;
                return new Model { Id = $"{route}/{model}", Name = String(item, "name") ?? model, Type = "language",
                    OwnedBy = String(item, "owned_by") ?? Id, Description = String(item, "description"), Created = ProviderModelJson.ReadCreated(item) };
            }).ToArray();
    }

    public async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (clientName, body) = Payload(request, false);
        using var client = clients.CreateClient(clientName);
        return await NativeHttp.PostAsync<Dictionary<string, JsonElement>, ChatCompletion>(client, "chat/completions", body, NoAuth, NoHeaders, Json, ct);
    }

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var (clientName, body) = Payload(request, true);
        using var client = clients.CreateClient(clientName);
        await foreach (var part in NativeHttp.StreamAsync<Dictionary<string, JsonElement>, ChatCompletionUpdate>(client, "chat/completions",
            body, NoAuth, NoHeaders, Json, part => part.AdditionalProperties?.ContainsKey("error") == true, ct)) yield return part;
    }

    private static (string Client, Dictionary<string, JsonElement> Body) Payload(ChatCompletionOptions request, bool stream)
    {
        var separator = request.Model.IndexOf('/');
        if (separator <= 0 || string.IsNullOrWhiteSpace(request.Model[(separator + 1)..]))
            throw new ProviderRequestException("Use an UncloseAI model of the form uncloseai/hermes/<model> or uncloseai/qwen/<model>.");
        var client = request.Model[..separator].ToLowerInvariant() switch
        {
            "hermes" => HermesClient,
            "qwen" => QwenClient,
            _ => throw new ProviderRequestException("UncloseAI requires a Hermes or Qwen model route.")
        };
        var body = NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);
        body["model"] = JsonSerializer.SerializeToElement(request.Model[(separator + 1)..]);
        if (request.Store == false) body.Remove("store");
        return (client, body);
    }
}
