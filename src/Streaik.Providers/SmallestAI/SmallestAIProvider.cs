using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class SmallestAIRegistration
{
    public static IServiceCollection AddSmallestAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SmallestAIProvider.Id, "https://api.smallest.ai/");
        return services.AddProvider<SmallestAIProvider>(SmallestAIProvider.Id);
    }
}

internal sealed partial class SmallestAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id, "waves/v1/"), INativeChatOptionsProvider,
        IChatAudioRoutingProvider, ISpeechProvider, IStreamingSpeechEventsProvider, ITranscriptionProvider, IRealtimeTokenProvider
{
    internal const string Id = "smallestai";
    private const string Lightning = "lightning_v3.1", LightningPro = "lightning_v3.1_pro";
    private const string Pulse = "pulse", Pulse2 = "pulse-2", PulsePro = "pulse-pro";
    private const string Owner = "SmallestAI";
    private static readonly HashSet<string> ReservedRealtime = new(StringComparer.OrdinalIgnoreCase) { "agent_id", "mode" };

    public bool IsSpeechModel(string model) => NormalizeSpeechModel(model.Split('/', 2)[0]) is Lightning or LightningPro;
    public bool IsTranscriptionModel(string model) => model.ToLowerInvariant() is Pulse or PulsePro;
    private static string NormalizeSpeechModel(string model) => model.Trim().ToLowerInvariant().Replace('-', '_');

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { Length: > 0 } key || string.IsNullOrWhiteSpace(key)) yield break;
        yield return new() { Id = "electron", Name = "electron", OwnedBy = Owner, Type = "language" };
        foreach (var model in new[] { Lightning, LightningPro })
            yield return new() { Id = model, Name = model, OwnedBy = Owner, Type = "speech", Tags = ["realtime", "realtime-token"] };
        foreach (var model in new[] { Pulse, Pulse2, PulsePro })
            yield return new() { Id = model, Name = model, OwnedBy = Owner, Type = "transcription",
                Tags = model == PulsePro ? null : model == Pulse ? ["realtime", "realtime-token", "transcription-file"] : ["realtime", "realtime-token"],
                Description = model == Pulse2 ? "English-only realtime WebSocket transcription." : model == PulsePro ? "English-only batch transcription." : "Multilingual transcription." };

        using var client = CreateClient();
        var voices = await NativeHttp.GetAsync<JsonElement>(client, "waves/v1/lightning-v3.1/get_voices", Bearer(key), ct);
        var seen = new HashSet<string>(["electron", Lightning, LightningPro, Pulse, Pulse2, PulsePro], StringComparer.OrdinalIgnoreCase);
        // The voice catalog does not distinguish the Pro pool. Only publish standard model shortcuts.
        foreach (var voice in Array(Property(voices, "voices")))
        {
            var voiceId = String(voice, "voiceId") ?? String(voice, "voice_id") ?? String(voice, "id");
            if (string.IsNullOrWhiteSpace(voiceId) || !seen.Add($"{Lightning}/{voiceId}")) continue;
            var tags = Property(voice, "tags");
            var languages = Property(tags, "language");
            yield return new() { Id = $"{Lightning}/{voiceId}", Name = String(voice, "displayName") ?? String(voice, "name") ?? voiceId,
                Type = "speech", OwnedBy = Owner, Tags = new[] { "realtime", "realtime-token", String(tags, "gender"), String(tags, "accent") }
                    .Concat(languages.ValueKind == JsonValueKind.String ? [languages.GetString()] : Array(languages).Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()))
                    .Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!).ToArray() };
        }

        const int pageSize = 100;
        for (var page = 1; ; page++)
        {
            var listing = await NativeHttp.GetAsync<JsonElement>(client, $"atoms/v1/agent?page={page}&offset={pageSize}&archived=false", Bearer(key), ct);
            var data = Property(listing, "data");
            var agents = Array(Property(data, "agents")).ToArray();
            var added = false;
            foreach (var agent in agents)
            {
                var id = String(agent, "_id") ?? String(agent, "id");
                if (!ValidAgentId(id) || Property(agent, "archived").ValueKind == JsonValueKind.True || !seen.Add(id!)) continue;
                added = true;
                yield return new() { Id = id!, Name = String(agent, "name") ?? id!, Type = "audio", OwnedBy = Owner,
                    Description = String(agent, "description"), Tags = ["realtime", "realtime-token"] };
            }
            var total = Property(data, "total");
            if (!added || agents.Length < pageSize || (total.ValueKind == JsonValueKind.Number && total.TryGetInt64(out var count) && count > 0 && (long)page * pageSize >= count)) break;
        }
    }

    public async Task<RealtimeTokenResponse> CreateRealtimeTokenAsync(string model, RealtimeTokenRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        RealtimeOptions.ValidateNativeConfig(request.SessionConfig);
        var options = NativeMediaOptions.ReadScoped(Id, request.SessionConfig?.ProviderOptions, ReservedRealtime)
            .ToDictionary(x => x.Key, x => (object?)x.Value);
        var native = model.Split('/', 2)[0].ToLowerInvariant();
        var key = ApiKey();
        using var client = CreateClient();
        if (native is Pulse or Pulse2 or PulsePro || IsSpeechModel(model))
        {
            var ttl = 300;
            if (options.TryGetValue("ttl_seconds", out var value) && (value is not JsonElement { ValueKind: JsonValueKind.Number } seconds
                || !seconds.TryGetInt32(out ttl) || ttl is < 30 or > 900))
                throw new ProviderRequestException("SmallestAI ttl_seconds must be an integer from 30 to 900.");
            options["ttl_seconds"] = ttl;
            var result = await NativeHttp.PostAsync<object, JsonElement>(client, "console/v1/auth/token", options, Bearer(key), headers, Json, ct);
            var token = RealtimeOptions.Required(result, "access_token", key);
            var expiry = RealtimeOptions.ReadDate(String(result, "expires_at"));
            var expiresIn = Property(result, "expires_in");
            if (!token.StartsWith("wat_", StringComparison.Ordinal) || String(result, "token_type") != "Bearer"
                || expiry is null || expiry <= DateTimeOffset.UtcNow || expiresIn.ValueKind != JsonValueKind.Number
                || !expiresIn.TryGetInt32(out var lifetime) || lifetime is < 30 or > 900)
                throw new JsonException("SmallestAI returned an invalid Waves token or expiry.");
            var url = native switch
            {
                Pulse or Pulse2 => $"wss://api.smallest.ai/waves/v1/stt/live?model={native}",
                // Pulse Pro uses the token for HTTP inference; it does not have a WebSocket worker.
                PulsePro => "https://api.smallest.ai/waves/v1/stt/?model=pulse-pro",
                _ => "wss://api.smallest.ai/waves/v1/tts/live"
            };
            return new() { Token = token, Url = url, ExpiresAt = expiry.Value.ToUnixTimeSeconds() };
        }

        if (native == "electron" || !ValidAgentId(model))
            throw new ProviderRequestException("SmallestAI realtime requires a Waves model or an Atoms agent ID.");
        options["agent_id"] = model;
        options["mode"] = "webcall";
        var body = await NativeHttp.PostAsync<object, JsonElement>(client, "atoms/v1/conversation/register-call", options, Bearer(key), headers, Json, ct);
        if (Property(body, "status").ValueKind == JsonValueKind.False) throw new JsonException("SmallestAI could not register the Atoms call.");
        var data = Property(body, "data");
        var access = RealtimeOptions.Required(data, "access_token", key);
        var expires = Property(data, "expires_in");
        var secondsToLive = expires.ValueKind == JsonValueKind.Number && expires.TryGetInt32(out var ttlSeconds) && ttlSeconds > 0 ? ttlSeconds : 30;
        return new() { Token = access, ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(secondsToLive).ToUnixTimeSeconds(),
            Url = $"wss://api.smallest.ai/atoms/v1/agent/connect?token={Uri.EscapeDataString(access)}" };
    }

    private static bool ValidAgentId(string? model) => model is { Length: > 0 and <= 256 }
        && model.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');
}
