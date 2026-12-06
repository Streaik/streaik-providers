using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Catalog;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;

namespace Streaik.Providers;

public static class SubQProviderRegistration
{
    public static IServiceCollection AddSubQ(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SubQProvider.Id, "https://api.subq.ai/v1/");
        return services.AddProvider<SubQProvider>(SubQProvider.Id);
    }
}

internal sealed partial class SubQProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), IResponsesProvider, INativeChatOptionsProvider, IDecisionsProvider
{
    internal const string Id = "subq";
    private readonly BearerTextEndpoints responses = new(clients, credentials, Id);
    private static readonly Lazy<Dictionary<string, Model>> Catalog = new(() =>
        (ProviderCatalog.ReadModels(Id)?.Deserialize<ModelResponse>(MediaHttp.Json)?.Data ?? [])
            .ToDictionary(model => NativeModel(model.Id), StringComparer.OrdinalIgnoreCase));

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in base.ListModelsAsync(ct))
        {
            model.Id = NativeModel(model.Id);
            if (Catalog.Value.TryGetValue(model.Id, out var catalog))
            {
                model.Name = catalog.Name ?? model.Name;
                model.Description = catalog.Description ?? model.Description;
                model.ContextWindow ??= catalog.ContextWindow;
                model.MaxTokens ??= catalog.MaxTokens;
                model.Pricing ??= catalog.Pricing;
            }
            model.Type = IsDecisionModel(model.Id) ? "decision" : "language";
            yield return model;
        }
    }

    protected override void PrepareCompatibleRequest(ChatCompletionOptions request)
    {
        request.Model = GenerativeModel(request.Model);
        base.PrepareCompatibleRequest(request);
        // The upstream documents max_tokens, not max_completion_tokens.
        request.MaxTokens ??= request.MaxCompletionTokens;
        request.MaxCompletionTokens = null;
    }

    public override Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => WithEarlyAccessHint(() => base.CompleteChatAsync(request, headers, ct));

    public override IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => WithEarlyAccessHint(base.StreamChatAsync(request, headers, ct), ct);

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        request.Model = GenerativeModel(request.Model);
        return WithEarlyAccessHint(() => responses.CreateResponseAsync(request, headers, ct));
    }

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        request.Model = GenerativeModel(request.Model);
        return WithEarlyAccessHint(responses.StreamResponseAsync(request, headers, ct), ct);
    }

    private static string NativeModel(string? model)
        => model?.StartsWith(Id + "/", StringComparison.OrdinalIgnoreCase) == true ? model[(Id.Length + 1)..] : model ?? "";

    private static bool IsDecisionModel(string nativeModel)
        => Catalog.Value.TryGetValue(nativeModel, out var model)
            ? model.Type == "decision" : nativeModel.StartsWith("subq-snap", StringComparison.OrdinalIgnoreCase);

    private static string GenerativeModel(string? model)
    {
        var native = NativeModel(model);
        if (IsDecisionModel(native))
            throw new ProviderRequestException("SubQ Snap models are decision models; use the Decisions API instead.", 422);
        return native;
    }

    private static async Task<T> WithEarlyAccessHint<T>(Func<Task<T>> send)
    {
        try { return await send(); }
        catch (HttpRequestException error) when (IsAccessError(error)) { throw EarlyAccess(error); }
    }

    private static async IAsyncEnumerable<T> WithEarlyAccessHint<T>(IAsyncEnumerable<T> stream, [EnumeratorCancellation] CancellationToken ct)
    {
        await using var updates = stream.GetAsyncEnumerator(ct);
        while (true)
        {
            try { if (!await updates.MoveNextAsync()) yield break; }
            catch (HttpRequestException error) when (IsAccessError(error)) { throw EarlyAccess(error); }
            yield return updates.Current;
        }
    }

    private static bool IsAccessError(HttpRequestException error)
        => error.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound;

    private static UpstreamHttpException EarlyAccess(HttpRequestException error)
        => new(error.StatusCode!.Value, "SubQ Chat Completions and Responses are in early access; the API key may not be enabled for this endpoint or model."
            + (error is UpstreamHttpException { Diagnostic: { } detail } ? " " + detail : ""));
}
