using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class TelenowRegistration
{
    public static IServiceCollection AddTelenow(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, TelenowProvider.Id, "https://api.telenow.ai/");
        return services.AddProvider<TelenowProvider>(TelenowProvider.Id);
    }
}

internal sealed class TelenowProvider(IHttpClientFactory clients, IProviderCredentials credentials) : IModelListingProvider, IRealtimeTokenProvider
{
    internal const string Id = "telenow";
    private const string Socket = "wss://api.telenow.ai/ws/web-agent";

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { Length: > 0 } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        const int limit = 200;
        var seen = new HashSet<Guid>();
        for (var offset = 0; ;)
        {
            var result = await NativeHttp.GetAsync<JsonElement>(client, $"api/v1/agents?is_active=true&limit={limit}&offset={offset}", Auth(key), ct);
            if (Property(result, "agents") is not { ValueKind: JsonValueKind.Array } agents ||
                Property(result, "total") is not { ValueKind: JsonValueKind.Number } total || !total.TryGetInt32(out var count) || count < 0)
                throw new JsonException("Invalid Telenow agent list.");
            foreach (var agent in agents.EnumerateArray())
            {
                if (Property(agent, "is_active").ValueKind != JsonValueKind.True || !Guid.TryParseExact(String(agent, "id"), "D", out var id) ||
                    id == Guid.Empty || !seen.Add(id)) continue;
                var name = String(agent, "name");
                var description = String(agent, "description");
                yield return new() { Id = $"agents/{id:D}", Name = !string.IsNullOrWhiteSpace(name) && !name.Contains(key, StringComparison.Ordinal) ? name : $"{id:D}",
                    Description = description?.Contains(key, StringComparison.Ordinal) == true ? null : description,
                    OwnedBy = "Telenow", Type = "audio", Tags = ["realtime"] };
            }
            var length = agents.GetArrayLength();
            if (length == 0 || (long)offset + length >= count) yield break;
            offset += length;
        }
    }

    public async Task<RealtimeTokenResponse> CreateRealtimeTokenAsync(string model, RealtimeTokenRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        const string prefix = "agents/";
        if (!model.StartsWith(prefix, StringComparison.Ordinal) || !Guid.TryParseExact(model[prefix.Length..], "D", out var agent) || agent == Guid.Empty)
            throw new ProviderRequestException("Choose a Telenow agent model.", 400);
        RealtimeOptions.ValidateNativeConfig(request.SessionConfig);
        var body = RealtimeOptions.Read(request, Id);
        if (body.Any(option => option.Key is not ("variables" or "firstResponse")))
            throw new ProviderRequestException("Telenow session options support variables and firstResponse. The model fixes the agent and call mode.", 400);
        body["agentId"] = agent.ToString("D");
        body["mode"] = "agent";
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var message = new HttpRequestMessage(HttpMethod.Post, "api/sessions/init-web-call") { Content = JsonContent.Create(body) };
        Auth(key)(message.Headers);
        // The REST response has no expiry. Offer a conservative local bind deadline, not a call duration or a provider TTL.
        var joinBy = DateTimeOffset.UtcNow.AddSeconds(45).ToUnixTimeSeconds();
        using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
            throw new ProviderRequestException("Telenow rejected the web call. Check API access and the agent configuration.",
                (int)response.StatusCode is >= 400 and < 500 ? (int)response.StatusCode : 502);
        var result = await NativeHttp.ReadAsync<JsonElement>(response, JsonSerializerOptions.Web, ct);
        var data = Property(result, "data");
        if (Property(result, "success").ValueKind != JsonValueKind.True || String(data, "status") != "active" ||
            String(data, "websocketUrl") != Socket || String(data, "sessionId") is not { Length: > 0 and <= 256 } session ||
            session.Any(c => c is < '!' or > '~') || session.Contains(key, StringComparison.Ordinal) ||
            session.StartsWith("vai_live_", StringComparison.OrdinalIgnoreCase) || joinBy <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            throw new JsonException("Telenow returned an invalid or expired web call credential.");
        return new() { Token = session, Url = Socket, ExpiresAt = joinBy };
    }

    private static Action<HttpRequestHeaders> Auth(string key) => headers => headers.Add("X-API-Key", key);
}
