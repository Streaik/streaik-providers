using System.Net;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;

namespace Streaik.Providers;

public static class TrustedRouterProviderRegistration
{
    public static IServiceCollection AddTrustedRouter(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, TrustedRouterProvider.Id, "https://api.trustedrouter.com/v1/");
        return services.AddProvider<TrustedRouterProvider>(TrustedRouterProvider.Id);
    }
}

internal sealed class TrustedRouterProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "trustedrouter";
    private readonly BearerTextEndpoints _responses = new(clients, credentials, Id, providerOptionsEnvelope: true, legacyMetadata: true);
    protected override bool AcceptChatOptionEnvelopes => true;

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _responses.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _responses.StreamResponseAsync(request, headers, ct);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        await using var results = base.ListModelsAsync(ct).GetAsyncEnumerator(ct);
        var catalogUnavailable = false;
        bool hasModel;
        try { hasModel = await results.MoveNextAsync(); }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)
        {
            // Older deployments lack a discovery endpoint. Authentication and transport errors must not use this fallback.
            hasModel = false;
            catalogUnavailable = true;
        }
        while (hasModel)
        {
            yield return results.Current;
            hasModel = await results.MoveNextAsync();
        }
        if (!catalogUnavailable) yield break;
        foreach (var (name, description) in Presets)
        {
            ct.ThrowIfCancellationRequested();
            yield return new() { Id = Id + "/" + name, Name = name, Description = description, OwnedBy = "TrustedRouter", Type = "language" };
        }
    }

    private static readonly (string Name, string Description)[] Presets =
    [
        ("auto", "Automatic provider failover and routing preset."),
        ("eu", "Europe-focused routing preset using the TrustedRouter EU regional API."),
        ("socrates", "Rolling Socrates advisor preset."),
        ("socrates-1.1", "Pinned version 1.1 of the Socrates advisor preset."),
        ("iris-2.0", "Version 2.0 of the Iris Synth preset."),
        ("prometheus-2.0", "Version 2.0 of the Prometheus Synth preset."),
        ("zeus-1.0", "Version 1.0 of the Zeus Synth preset."),
        ("openpatcher-s2", "Synthesis preset combining Kimi K3 with GLM 5.2."),
        ("openpatcher-g2", "Kimi K3 worker preset using Gemma 4 and Prometheus 2.0 as parallel advisors."),
        ("plato-pro-2.0", "GLM 5.2 preset advised by Prometheus 2.0."),
        ("iris-code-1.0", "Version 1.0 of the Iris code-focused preset."),
        ("prometheus-code-1.0", "Version 1.0 of the Prometheus code-focused preset."),
        ("zeus-code-1.0", "Version 1.0 of the Zeus code-focused preset.")
    ];
}
