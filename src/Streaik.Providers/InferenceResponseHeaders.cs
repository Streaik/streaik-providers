using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Providers;

// Copy only documented routing evidence, before the first stream frame (including on HTTP errors).
internal sealed class InferenceResponseHeaders(IHttpContextAccessor accessor, string[] names) : DelegatingHandler
{
    internal static void Register(IServiceCollection services, string id, params string[] names)
    {
        services.AddHttpContextAccessor();
        services.AddHttpClient(id).AddHttpMessageHandler(sp =>
            new InferenceResponseHeaders(sp.GetRequiredService<IHttpContextAccessor>(), names));
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var response = await base.SendAsync(request, ct);
        if (request.Method == HttpMethod.Post && accessor.HttpContext?.Response is { HasStarted: false } downstream)
        {
            foreach (var name in names)
                if (response.Headers.TryGetValues(name, out var values) && values.ToArray() is [var value]
                    && value.Length is > 0 and <= 256 && value.All(c => c is >= ' ' and <= '~')
                    && (request.Headers.Authorization?.Parameter is not { Length: > 0 } key || !value.Contains(key, StringComparison.Ordinal)))
                    downstream.Headers[name] = value;
        }
        return response;
    }
}
