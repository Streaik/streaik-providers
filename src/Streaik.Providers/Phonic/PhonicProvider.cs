using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class PhonicRegistration
{
    public static IServiceCollection AddPhonic(this IServiceCollection services, bool callerOwnedKeys = false)
    {
        services.AddSingleton(new PhonicAccess(callerOwnedKeys));
        ProviderServiceCollectionExtensions.AddClient(services, PhonicProvider.Id, "https://api.phonic.ai/v1/");
        return services.AddProvider<PhonicProvider>(PhonicProvider.Id);
    }
}

internal sealed record PhonicAccess(bool CallerOwnedKeys);

internal sealed class PhonicProvider(IHttpClientFactory clients, IProviderCredentials credentials, IConfiguration configuration, PhonicAccess access)
    : IModelListingProvider, IRealtimeTokenProvider
{
    internal const string Id = "phonic";
    private readonly string project = configuration["Providers:phonic:Project"] ?? "main";
    // Unscoped start tokens can also observe all live calls in the issuing organization.
    private readonly bool authorized = access.CallerOwnedKeys || bool.TryParse(configuration["Providers:phonic:AllowOrganizationAccess"], out var allow) && allow;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var key = credentials.GetApiKey(Id);
        if (!authorized || string.IsNullOrWhiteSpace(key)) yield break;
        foreach (var model in StaticModelListing.Read(Id, ct)) yield return model;
        using var client = clients.CreateClient(Id);
        var result = await NativeHttp.GetAsync<JsonElement>(client, "agents?project=" + Uri.EscapeDataString(project), NativeHttp.Bearer(key), ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var agent in Array(Property(result, "agents")))
        {
            if (Property(agent, "is_disabled").ValueKind == JsonValueKind.True || String(agent, "input_modality") == "text"
                || String(Property(agent, "project"), "name") is { } scope && scope != project
                || String(agent, "name") is not { Length: > 0 } name || name.Contains(key, StringComparison.Ordinal) || !seen.Add(name)) continue;
            yield return new() { Id = $"agents/{Uri.EscapeDataString(project)}/{Uri.EscapeDataString(name)}", Name = name,
                OwnedBy = Id, Type = "audio", Tags = ["realtime", "voice", "agent"] };
        }
    }

    public async Task<RealtimeTokenResponse> CreateRealtimeTokenAsync(string model, RealtimeTokenRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!authorized) throw new ProviderRequestException("Phonic organization access is not enabled.", 403);
        if (!StaticModelListing.Read(Id, ct).Any(m => m.Id == model) &&
            !(model.Split('/') is ["agents", var scope, { Length: > 0 }] && Uri.UnescapeDataString(scope) == project))
            throw new ProviderRequestException("Choose a Phonic voice model or agent.");
        RealtimeOptions.ValidateNativeConfig(request.SessionConfig);
        if (RealtimeOptions.Read(request, Id).Count != 0) throw new ProviderRequestException("Configure Phonic on the conversation socket.");
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var content = JsonContent.Create(new { ttl_seconds = 60 });
        var expiry = DateTimeOffset.UtcNow.AddSeconds(60).ToUnixTimeSeconds();
        var body = await JsonAsync<JsonElement>(client, HttpMethod.Post, "auth/session_token", content, "Bearer", key, MediaJob.EmptyHeaders, ct);
        var token = RealtimeOptions.Required(body, "session_token", key);
        if (!token.StartsWith("ph_session_", StringComparison.Ordinal) || token.Length is <= 11 or > 4096 || token.Any(char.IsWhiteSpace)
            || token.Contains(key, StringComparison.Ordinal)) throw new JsonException("Invalid Phonic session token.");
        var reported = Property(body, "expires_at");
        if (reported.ValueKind == JsonValueKind.Number && reported.TryGetInt64(out var seconds)) expiry = Math.Min(expiry, seconds);
        else if (RealtimeOptions.ReadDate(String(body, "expires_at")) is { } date) expiry = Math.Min(expiry, date.ToUnixTimeSeconds());
        if (expiry <= DateTimeOffset.UtcNow.ToUnixTimeSeconds()) throw new JsonException("Expired Phonic token.");
        return new() { Url = "wss://api.phonic.ai/v1/sts/ws", Token = token, ExpiresAt = expiry };
    }
}
