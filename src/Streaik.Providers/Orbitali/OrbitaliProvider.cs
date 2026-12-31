using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class OrbitaliRegistration
{
    public static IServiceCollection AddOrbitali(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, OrbitaliProvider.Id, "https://api.orbitali.ai/public/v1/");
        return services.AddProvider<OrbitaliProvider>(OrbitaliProvider.Id);
    }
}

internal sealed class OrbitaliProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IRealtimeTokenProvider
{
    internal const string Id = "orbitali";

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var key = credentials.GetApiKey(Id);
        if (string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var agents = await NativeHttp.GetAsync<JsonElement>(client, "agents", NativeHttp.Bearer(key), ct);
        if (agents.ValueKind != JsonValueKind.Array) throw new JsonException("Invalid Orbitali agent list.");
        var seen = new HashSet<Guid>();
        foreach (var row in agents.EnumerateArray())
        {
            if (String(row, "status") != "active" || !Guid.TryParseExact(String(row, "id"), "D", out var id)
                || id == Guid.Empty || !seen.Add(id)) continue;
            var name = String(row, "name");
            yield return new() { Id = $"agents/{id:D}", Type = "audio", Tags = ["realtime", "agent"], OwnedBy = "Orbitali",
                Name = string.IsNullOrWhiteSpace(name) || name.Contains(key, StringComparison.Ordinal) ? id.ToString() : name };
        }
    }

    public async Task<RealtimeTokenResponse> CreateRealtimeTokenAsync(string model, RealtimeTokenRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!model.StartsWith("agents/", StringComparison.Ordinal) || model.Length != 43 ||
            !Guid.TryParseExact(model.AsSpan(7), "D", out var id) || id == Guid.Empty)
            throw new ProviderRequestException("Choose an Orbitali agent.", 400);
        RealtimeOptions.ValidateNativeConfig(request.SessionConfig);
        var options = RealtimeOptions.Read(request, Id);
        if (options.Count != 0 && (options.Count != 1 || options["context"] is not JsonObject context ||
            context.Any(p => p.Key is not ("scenario" or "locale")) ||
            context.ContainsKey("scenario") && (context["scenario"]?.GetValueKind() != JsonValueKind.String ||
                context["scenario"]!.ToString() is not { Length: <= 64 } scenario || !Regex.IsMatch(scenario, @"\A[a-z0-9]+(-[a-z0-9]+)*\z")) ||
            context.ContainsKey("locale") && context["locale"]?.ToString() is not ("en-US" or "es-ES" or "it-IT")))
            throw new ProviderRequestException("Invalid Orbitali context.", 400);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var post = new HttpRequestMessage(HttpMethod.Post, $"agents/{id:D}/realtime-sessions");
        post.Headers.Authorization = new("Bearer", key);
        if (options.Count != 0) post.Content = JsonContent.Create(options);
        using var response = await client.SendAsync(post, ct);
        if (!response.IsSuccessStatusCode) throw new ProviderRequestException("Orbitali rejected the session.", (int)response.StatusCode);
        var body = await NativeHttp.ReadAsync<JsonElement>(response, JsonSerializerOptions.Web, ct);
        var token = RealtimeOptions.Required(body, "token", key);
        var url = RealtimeOptions.Required(body, "websocketUrl", key);
        var now = DateTimeOffset.UtcNow;
        if (RealtimeOptions.ReadDate(String(body, "expiresAt")) is not { } expiry || expiry <= now || expiry > now.AddSeconds(65)
            || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "wss" || !uri.IsDefaultPort
            || !uri.IdnHost.EndsWith(".orbitali.ai", StringComparison.OrdinalIgnoreCase) || uri.UserInfo != "" || uri.Fragment != ""
            || url.Contains(key, StringComparison.Ordinal) || token.Contains(key, StringComparison.Ordinal) || token.StartsWith("orb_live_", StringComparison.Ordinal)
            || !Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query).TryGetValue("token", out var signed) || signed.Count != 1 || signed[0] != token)
            throw new JsonException("Invalid Orbitali voice credential.");
        return new() { Url = url, Token = token, ExpiresAt = expiry.ToUnixTimeSeconds() };
    }
}
