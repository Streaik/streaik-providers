using System.Text;
using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class VoiceLabProvider
{
    public async Task<RealtimeTokenResponse> CreateRealtimeTokenAsync(string model, RealtimeTokenRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var service = model switch { Stt => "stt", Live => "agent-live", _ when IsSpeechModel(model) => "tts",
            _ => throw new ProviderRequestException("This model does not use VoiceLab tickets.", 422) };
        var path = service == "agent-live" ? "agents/live" : service + "/stream";
        var socket = "wss://api.voicelab.uz/v1/" + path;
        using var client = clients.CreateClient(Id);
        using var message = NativeHttp.Post("ticket", new { transport = "websocket", service }, NativeHttp.Bearer(Key),
            new Dictionary<string, string>(), Json, "application/json");
        using var response = await NativeHttp.SendAsync(client, message, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        if (String(raw, "service") != service || String(raw, "transport") != "websocket" || String(raw, "websocket_url") != socket
            || !DateTimeOffset.TryParse(String(raw, "expires_at"), out var expiry) || expiry <= DateTimeOffset.UtcNow
            || String(raw, "ticket") is not { Length: > 0 and <= 8192 } ticket || ticket.Any(c => c < '!' || c > '~')
            || ticket.Contains(Key, StringComparison.Ordinal) || ticket.StartsWith("vlk_", StringComparison.Ordinal))
            throw new JsonException("Invalid VoiceLab realtime credential.");
        return new() { Token = ticket, Url = socket, ExpiresAt = expiry.ToUnixTimeSeconds() };
    }

    internal async Task<object> IceAsync(CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        var config = await NativeHttp.GetAsync<JsonElement>(client, "stt/rtc/ice", NativeHttp.Bearer(Key), ct);
        var servers = Array(Property(config, "iceServers")).Select(item => new
        {
            urls = Property(item, "urls"), username = String(item, "username"), credential = String(item, "credential")
        }).ToArray();
        var policy = String(config, "iceTransportPolicy");
        if (policy is not ("relay" or "all") || servers.Length == 0 || JsonSerializer.Serialize(servers).Contains(Key, StringComparison.Ordinal)
            || servers.Any(s => s.credential?.StartsWith("vlk_", StringComparison.Ordinal) == true)) throw new JsonException("Invalid ICE configuration.");
        return new { iceServers = servers, iceTransportPolicy = policy };
    }

    public async Task<RealtimeSessionResponse> CreateRealtimeSessionAsync(string model, RealtimeSessionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (model != Sado || !request.Sdp.StartsWith("v=0", StringComparison.Ordinal) || Encoding.UTF8.GetByteCount(request.Sdp) > 24576)
            throw new ProviderRequestException("A complete Sado SDP offer is required.", 422);
        var options = request.SessionConfig?.ProviderOptions?.GetValueOrDefault(Id) ?? default;
        var language = String(options, "language") ?? request.SessionConfig?.InputAudioTranscription?.Language ?? "auto";
        var diarization = ProviderModelJson.ReadInt32(options, "diarization_ms") ?? 0;
        var offer = new { type = "offer", sdp = request.Sdp, language, diarization_ms = diarization };
        if (diarization is not (0 or 320 or 640) || JsonSerializer.SerializeToUtf8Bytes(offer, Json).Length > 32768)
            throw new ProviderRequestException("Invalid Sado offer options or size.", 422);
        using var client = clients.CreateClient(Id);
        var (reply, _) = await NativeHttp.PostJsonAsync(client, "stt/rtc/offer", offer, NativeHttp.Bearer(Key), new Dictionary<string, string>(), Json, ct);
        if (String(reply, "type") != "answer" || String(reply, "sdp") is not { } sdp || !sdp.StartsWith("v=0", StringComparison.Ordinal)
            || sdp.Contains(Key, StringComparison.Ordinal)) throw new JsonException("Invalid VoiceLab SDP answer.");
        // Correlation only: the upstream answer does not carry a session identifier.
        return new() { Sdp = sdp, SessionId = Guid.NewGuid().ToString("N") };
    }
}
