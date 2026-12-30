using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class Db60Provider : IRealtimeTokenProvider, IRealtimeSessionProvider
{
    private static Guid Agent(string model) => model.StartsWith("agents/", StringComparison.Ordinal)
        && Guid.TryParseExact(model.AsSpan(7), "D", out var id) && id != Guid.Empty && model.Length == 43
        ? id : throw new ProviderRequestException("Select a 60dB agent.", 422);

    private async Task<(JsonElement Data, Guid Call)> StartAsync(Guid agent, string endpoint, object body, CancellationToken ct)
    {
        var key = ApiKey();
        using var client = CreateClient();
        using var message = NativeHttp.Post($"/agents/{agent:D}/{endpoint}", body, Bearer(key), new Dictionary<string, string>(), Json, "application/json");
        using var response = await NativeHttp.SendAsync(client, message, ct, errorText: _ => "60dB could not start the agent call.");
        var result = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var data = Property(result, "data");
        var call = Property(data, "call");
        if (Property(result, "success").ValueKind != JsonValueKind.True || !Guid.TryParseExact(String(call, "id"), "D", out var id)
            || id == Guid.Empty || (call.TryGetProperty("agent_id", out _) && !string.Equals(String(call, "agent_id"), agent.ToString(), StringComparison.OrdinalIgnoreCase)))
            throw InvalidCall();
        return (data, id);
    }

    public async Task<RealtimeTokenResponse> CreateRealtimeTokenAsync(string model, RealtimeTokenRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        RealtimeOptions.ValidateNativeConfig(request.SessionConfig);
        var options = RealtimeOptions.Read(request, Id);
        if (options.Any(p => p.Key is not ("overrides" or "metadata") || p.Value is not System.Text.Json.Nodes.JsonObject))
            throw new ProviderRequestException("Stream calls accept only overrides and metadata objects.");
        var issued = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var (data, call) = await StartAsync(Agent(model), "stream-calls", options, ct);
        var endpoint = $"wss://api.60db.ai/ws/agents/stream/{call:D}";
        var prefix = endpoint + "?token=";
        if (String(data, "url") is not { } url || !url.StartsWith(prefix, StringComparison.Ordinal)
            || ProviderModelJson.ReadInt32(data, "expires_in") is not (> 0 and <= 55 and var ttl)
            || issued + ttl <= DateTimeOffset.UtcNow.ToUnixTimeSeconds()) throw InvalidCall();
        var token = url[prefix.Length..];
        if (token.Length is 0 or > 2048 || token.StartsWith("sk_", StringComparison.OrdinalIgnoreCase) || token.Contains(ApiKey(), StringComparison.Ordinal)
            || token.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.' or '~' or '='))) throw InvalidCall();
        return new() { Url = endpoint, Token = token, ExpiresAt = issued + ttl };
    }

    public async Task<RealtimeSessionResponse> CreateRealtimeSessionAsync(string model, RealtimeSessionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        RealtimeOptions.ValidateNativeConfig(request.SessionConfig);
        var offer = request.Sdp;
        if (request.SessionConfig?.ProviderOptions is { Count: > 0 } || offer is not { Length: <= 32768 }
            || !offer.StartsWith("v=0", StringComparison.Ordinal) || !offer.Contains("\nm=audio ", StringComparison.Ordinal)
            || !offer.Contains("\nm=application ", StringComparison.Ordinal))
            throw new ProviderRequestException("A complete SDP offer with audio and a control channel is required.");
        var (data, call) = await StartAsync(Agent(model), "web-calls", new { offer }, ct);
        if (String(data, "answer") is not { } answer || !answer.StartsWith("v=0", StringComparison.Ordinal)
            || answer.Contains(ApiKey(), StringComparison.Ordinal)) throw InvalidCall();
        return new() { SessionId = call.ToString(), Sdp = answer };
    }

    private static JsonException InvalidCall() => new("Invalid 60dB call credential.");
}
