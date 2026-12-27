using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Catalog;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class GoogleGeminiProvider
{
    private static readonly Lazy<JsonObject?> TranscriptionRates = new(() => ProviderCatalog.ReadPricing("google"));

    private async Task<TranscriptionResponse> TranscribeDedicatedAsync(string model, Stream audio, string mediaType,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, CancellationToken ct)
    {
        var body = new JsonObject();
        if (options is not null)
            foreach (var (name, value) in options)
                if (name is "generation_config" or "service_tier") body[name] = Copy(value);
        var wordTimings = options?.TryGetValue("timestampGranularities", out var granularities) == true
            && Array(granularities).Any(value => value.ValueKind == JsonValueKind.String && value.ValueEquals("word"));
        if (!string.IsNullOrWhiteSpace(language) || wordTimings)
        {
            if (!body.ContainsKey("generation_config")) body["generation_config"] = new JsonObject();
            if (body["generation_config"] is JsonObject generation)
            {
                if (!generation.ContainsKey("transcription_config")) generation["transcription_config"] = new JsonObject();
                if (generation["transcription_config"] is JsonObject config)
                {
                    if (!string.IsNullOrWhiteSpace(language) && !config.ContainsKey("language_codes"))
                        config["language_codes"] = new JsonArray(JsonValue.Create(language));
                    if (wordTimings)
                    {
                        if (!config.ContainsKey("mode")) config["mode"] = new JsonObject { ["type"] = "verbatim" };
                        if (config["mode"] is JsonObject mode && mode["type"] is JsonValue type
                            && type.TryGetValue<string>(out var name) && name == "verbatim" && !mode.ContainsKey("timestamp_granularities"))
                            mode["timestamp_granularities"] = new JsonArray(JsonValue.Create("word"));
                    }
                }
            }
        }
        body["model"] = model;
        body["input"] = new JsonArray(new JsonObject { ["type"] = "audio", ["mime_type"] = mediaType,
            ["data"] = await BoundedBase64Async(audio, InlineLimit, ct) });
        body["store"] = false;
        var (result, responseHeaders) = await PostGoogleMediaAsync(InteractionsPath, body, ct, revision: true);
        var parts = OutputParts(result).Where(part => String(part, "type") == "text").ToArray();
        var text = String(result, "output_text") ?? (parts.Length == 0 ? throw new JsonException("Missing Google transcript.")
            : string.Concat(parts.Select(part => String(part, "text"))));
        var annotations = parts.SelectMany(part => Array(Property(part, "annotations"))).ToArray();
        var words = annotations.Where(annotation => String(annotation, "type") == "word_info").ToArray();
        var segments = new List<TranscriptionSegment>();
        foreach (var word in words)
            if (String(word, "text") is { } value && Seconds(word, "start_offset") is { } start && Seconds(word, "end_offset") is { } end && end >= start)
                segments.Add(new() { Text = value, StartSecond = start, EndSecond = end });

        var usage = Property(result, "usage");
        var native = new Dictionary<string, JsonElement>();
        if (usage.ValueKind == JsonValueKind.Object) native["usage"] = usage;
        if (annotations.Length != 0) native["annotations"] = JsonSerializer.SerializeToElement(annotations);
        if (parts.Length != 0 && annotations.Length != 0) native["content"] = JsonSerializer.SerializeToElement(parts);
        var cost = BatchTranscriptionCost(model, usage, String(result, "service_tier") ?? (body["service_tier"] as JsonValue)?.ToString());
        NativeUsageObserver?.Invoke(usage, cost, null);
        return new() { Text = text, Language = words.Select(word => String(word, "language_code")).FirstOrDefault(code => code is not null) ?? language,
            Segments = segments, Words = segments.Count > 0 ? segments : null, Usage = TranscriptionJson.Usage(result),
            Response = new() { Timestamp = DateTime.UtcNow, Headers = responseHeaders, Body = result },
            ProviderMetadata = ReportedProviderCost.Attach(native.Count == 0 ? null : new() { ["google"] = JsonSerializer.SerializeToElement(native) }, cost) };
    }

    private static double? Seconds(JsonElement value, string name) => String(value, name) is { } raw && raw.EndsWith('s')
        && double.TryParse(raw.AsSpan(0, raw.Length - 1), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var seconds)
        && double.IsFinite(seconds) ? seconds : null;

    private static decimal? BatchTranscriptionCost(string model, JsonElement usage, string? tier)
    {
        if (!GoogleModelIds.IsBatchTranscription(model) || !StandardMediaTier(tier)
            || !TryMediaTokens(usage, "audio", "text", out var input, out var output)) return null;

        var rates = TranscriptionRates.Value?[$"google/{model}"]?["pricing"];
        if (rates is null || ProviderPrices.ReadPair(JsonSerializer.SerializeToElement(rates), "input", "output") is not { Input: { } inputRate, Output: { } outputRate }) return null;
        return input * inputRate + output * outputRate;
    }

    internal static bool StandardMediaTier(string? tier) => tier is null || tier.Equals("standard", StringComparison.OrdinalIgnoreCase)
        || tier.Equals("default", StringComparison.OrdinalIgnoreCase);

    internal static bool TryMediaTokens(JsonElement usage, string inputModality, string outputModality, out int input, out int output)
    {
        input = output = 0;
        if (!Count(Property(usage, "total_input_tokens"), out input) || !Count(Property(usage, "total_output_tokens"), out output)
            || new[] { "total_cached_tokens", "total_thought_tokens", "total_tool_use_tokens" }.Any(name =>
                Property(usage, name) is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } extra && (!Count(extra, out var count) || count != 0))
            || (Property(usage, "total_tokens") is { ValueKind: not JsonValueKind.Undefined } total && (!Count(total, out var sum) || sum != input + (long)output))
            || !MatchesModality(Property(usage, "input_tokens_by_modality"), inputModality, input)
            || !MatchesModality(Property(usage, "output_tokens_by_modality"), outputModality, output)) return false;
        return true;

        static bool Count(JsonElement token, out int count)
        {
            count = 0;
            return token.ValueKind == JsonValueKind.Number && token.TryGetInt32(out count) && count >= 0;
        }

        static bool MatchesModality(JsonElement details, string modality, int total)
        {
            if (details.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return true;
            if (details.ValueKind != JsonValueKind.Array) return false;
            long sum = 0;
            foreach (var detail in details.EnumerateArray())
            {
                if (!Count(Property(detail, "tokens"), out var count) || count > 0 &&
                    !string.Equals(String(detail, "modality"), modality, StringComparison.OrdinalIgnoreCase)) return false;
                sum += count;
            }
            return sum == total;
        }
    }
}
