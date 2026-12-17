using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Loynd;

public static class LoyndProviderRegistration
{
    public static IServiceCollection AddLoynd(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, LoyndProvider.Id, "https://api.loynd.no/");
        return services.AddProvider<LoyndProvider>(LoyndProvider.Id, LoyndProvider.StorageKeyHeader);
    }
}

internal sealed class LoyndProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id, "v1/"), INativeChatOptionsProvider
{
    internal const string Id = "loynd";
    internal const string StorageKeyHeader = "X-Loynd-Storage-Key";

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        var key = ConfiguredApiKey();
        var result = await NativeHttp.GetAsync<JsonElement>(client, CompatiblePath("models"),
            string.IsNullOrWhiteSpace(key) ? _ => { } : Bearer(key), ct);
        foreach (var entry in Array(Property(result, "data")))
        {
            var model = String(entry, "id");
            if (string.IsNullOrWhiteSpace(model) || model is "free" or "loynd-lite"
                || Property(entry, "available").ValueKind == JsonValueKind.False) continue;

            // Loynd publishes EUR or NOK prices; ModelPricing has no currency field.
            yield return new Model
            {
                Id = model, Name = String(entry, "name") ?? model, Type = "model",
                OwnedBy = String(entry, "owned_by") ?? Id, Description = String(entry, "description"),
                ContextWindow = ReadInt(entry, "context_length"), MaxTokens = ReadInt(entry, "max_completion_tokens")
            };
        }
    }

    public override Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompleteWithHeadersAsync(request, headers, ct, null);

    internal async Task<ChatCompletion> CompleteWithHeadersAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        CancellationToken ct, Action<HttpResponseHeaders>? onHeaders)
    {
        using var client = CreateClient();
        using var upstream = ChatRequest(request, headers, false);
        using var response = await NativeHttp.SendAsync(client, upstream, ct);
        onHeaders?.Invoke(response.Headers);
        return await NativeHttp.ReadAsync<ChatCompletion>(response, Json, ct);
    }

    public override IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => StreamWithHeadersAsync(request, headers, ct, null);

    internal async IAsyncEnumerable<ChatCompletionUpdate> StreamWithHeadersAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct, Action<HttpResponseHeaders>? onHeaders)
    {
        using var client = CreateClient();
        using var upstream = ChatRequest(request, headers, true);
        using var response = await NativeHttp.SendAsync(client, upstream, ct);
        onHeaders?.Invoke(response.Headers);
        await foreach (var part in NativeHttp.ReadSseAsync<ChatCompletionUpdate>(response, Json, _ => false, ct)) yield return part;
    }

    private HttpRequestMessage ChatRequest(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, bool stream)
    {
        PrepareCompatibleRequest(request);
        request.Stream = stream;
        request.MaxTokens ??= request.MaxCompletionTokens;
        request.MaxCompletionTokens = null;
        return NativeHttp.Post(ChatEndpointPath, BuildCompatiblePayload(request, stream), ChatAuth(), headers, Json,
            stream ? "text/event-stream" : "application/json");
    }

    private static int? ReadInt(JsonElement value, string name)
        => Property(value, name) is { ValueKind: JsonValueKind.Number } member && member.TryGetInt32(out var number) ? number : null;
}
