using System.Runtime.CompilerServices;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;

namespace Streaik.Providers;

public static class PyroisRegistration
{
    public static IServiceCollection AddPyrois(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, PyroisProvider.Id, (sp, client) =>
        {
            var supplied = sp.RequestSetting(PyroisProvider.Id, "Endpoint");
            var endpoint = supplied ?? sp.GetService<IConfiguration>()?["Providers:pyrois:Endpoint"];
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme != "https" || !uri.IsDefaultPort
                || !uri.IdnHost.EndsWith(".pyrois.run", StringComparison.OrdinalIgnoreCase) || uri.IdnHost.Length <= ".pyrois.run".Length
                || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0
                || uri.AbsolutePath.TrimEnd('/') is not ("" or "/v1"))
                throw new ProviderRequestException("Pyrois requires an HTTPS workload URL on a subdomain of pyrois.run, optionally ending in /v1.", supplied is null ? 503 : 400);
            client.BaseAddress = new Uri(uri.GetLeftPart(UriPartial.Authority) + "/v1/");
        });
        return services.AddProvider<PyroisProvider>(PyroisProvider.Id);
    }
}

internal sealed class PyroisProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "pyrois";
    public bool UsesScopedChatOptions => true;
    protected override bool AcceptChatOptionEnvelopes => true;

    // AI Happey's catalog entry is a fallback for dedicated deployments without an upstream model catalog.
    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        await Task.CompletedTask;
        yield return new() { Id = "qwen3-coder-30b-a3b-instruct", Name = "Qwen3-Coder 30B A3B", OwnedBy = "Qwen",
            Type = "language", ContextWindow = 65536 };
    }

    public override Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => base.CompleteChatAsync(request, UpstreamHeaders(headers), ct);

    public override IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => base.StreamChatAsync(request, UpstreamHeaders(headers), ct);

    private static IReadOnlyDictionary<string, string> UpstreamHeaders(IReadOnlyDictionary<string, string> headers)
        => headers.Where(header => !header.Key.Equals("X-Pyrois-Endpoint", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(header => header.Key, header => header.Value, StringComparer.OrdinalIgnoreCase);
}
