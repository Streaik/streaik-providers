using System.Text.Json;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class GoogleGeminiProvider
{
    // A five-minute, 48 kHz stereo PCM WAV is about 58 MB before base64 encoding.
    internal const int LyriaAudioLimit = 64 * 1024 * 1024;
    internal const int LyriaSignatureLimit = 8 * 1024 * 1024;

    // Full-song generations (including Lyria 4 edits) are billed per successful request, not per token.
    private const decimal Lyria4RequestCost = 0.10m;
    private static decimal? LyriaRequestCost(string model) => model switch
    {
        GoogleModelIds.Lyria4 => Lyria4RequestCost,
        GoogleModelIds.Lyria35 => 0.08m,
        _ => null
    };

    internal sealed record LyriaSong(IReadOnlyList<string> Text, JsonElement AudioPart, int? InputTokens, int? OutputTokens, decimal Cost);

    internal async Task<LyriaSong> GenerateLyriaChatAsync(IReadOnlyList<JsonElement> parts, bool wav, CancellationToken ct)
    {
        var body = new Dictionary<string, object> { ["contents"] = new[] { new { parts } } };
        if (wav) body["generationConfig"] = new
        {
            responseModalities = new[] { "AUDIO", "TEXT" }, responseFormat = new { audio = new { mimeType = "AUDIO_WAV" } }
        };
        var (result, _) = await PostLyria4JsonAsync("v1beta/models/lyria-4:generateContent", body, ct);

        var candidate = Array(Property(result, "candidates")).FirstOrDefault();
        if (String(Property(result, "promptFeedback"), "blockReason") is not (null or "BLOCK_REASON_UNSPECIFIED")
            || String(candidate, "finishReason") is "RECITATION" or "SAFETY" or "PROHIBITED_CONTENT" or "BLOCKLIST" or "SPII")
            throw new ProviderRequestException("Google blocked the music request. Change the prompt or use a different instrumental reference.", 422);

        var text = new List<string>();
        var audio = default(JsonElement);
        foreach (var part in Array(Property(Property(candidate, "content"), "parts")))
        {
            if (Property(part, "thought").ValueKind != JsonValueKind.True && String(part, "text") is { Length: > 0 } lyrics)
                text.Add(lyrics);
            if (IsLyriaAudioPart(part)) audio = part;
        }
        if (audio.ValueKind == JsonValueKind.Undefined)
            throw new JsonException("Google did not return Lyria 4 audio.");
        if (String(audio, "thoughtSignature") is not { Length: > 0 and <= LyriaSignatureLimit })
            throw new JsonException("Google did not return a valid Lyria 4 audio signature.");
        var usage = Property(result, "usageMetadata");
        NativeUsageObserver?.Invoke(usage, Lyria4RequestCost, null);
        return new(text, audio, Count("promptTokenCount"), Count("candidatesTokenCount"), Lyria4RequestCost);

        int? Count(string name) => Property(usage, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var count) ? count : null;
    }

    private async Task<(JsonElement Body, Dictionary<string, string> Headers)> PostLyria4JsonAsync<T>(string path, T body, CancellationToken ct, bool revision = false)
    {
        using var client = CreateClient();
        client.Timeout = Timeout.InfiniteTimeSpan;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(300));
        try
        {
            return await PostGoogleMediaAsync(client, path, body, deadline.Token, revision);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        { throw new ProviderRequestException("Google Lyria 4 timed out.", 504); }
    }

    internal static bool IsLyriaAudioPart(JsonElement part)
    {
        var inline = Property(part, "inlineData");
        return LyriaMime(String(inline, "mimeType")) is not null && String(inline, "data") is { Length: > 0 } data
            && data.Length <= (LyriaAudioLimit + 2L) / 3 * 4
            && System.Buffers.Text.Base64.IsValid(data.AsSpan(), out var size) && size is > 0 and <= LyriaAudioLimit;
    }

    internal static string? LyriaMime(string? mime) => mime?.ToLowerInvariant() switch
    {
        "audio/mpeg" or "audio/mp3" => "audio/mpeg",
        "audio/wav" or "audio/x-wav" => "audio/wav",
        _ => null
    };
}
