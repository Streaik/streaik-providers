using System.Text.Json;
using Streaik.Catalog;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal static class GoogleTranscriptionPricing
{
    private static readonly Lazy<Dictionary<string, JsonElement>> CatalogRates = new(() =>
        new[] { "standard", "flex", "priority", "contributor" }.ToDictionary(tier => tier, tier =>
            JsonSerializer.SerializeToElement(ProviderCatalog.ReadPricing(tier == "standard" ? "google" : $"google/{tier}"))));

    internal static decimal? InteractionCost(string model, JsonElement result, JsonElement usage, JsonElement requestedTier)
    {
        var status = Property(result, "status");
        if (!Absent(status) && !(status.ValueKind == JsonValueKind.String && status.ValueEquals("completed"))) return null;
        var effective = Property(result, "service_tier");
        if (Absent(effective)) effective = requestedTier;
        var tier = Absent(effective) ? "standard" : effective.ValueKind == JsonValueKind.String ? effective.GetString()!.ToLowerInvariant() : null;
        if (tier == "default") tier = "standard";
        // The asynchronous Batch API is not the synchronous Interactions file endpoint.
        if (tier is not ("standard" or "flex" or "priority" or "contributor")) return null;

        var resolved = Property(result, "model");
        if (!Absent(resolved) && (resolved.ValueKind != JsonValueKind.String || BareModel(resolved.GetString()!) != model)) return null;
        if (!Count(Property(usage, "total_input_tokens"), out var input) || !Count(Property(usage, "total_output_tokens"), out var output)
            || !OptionalCount("total_cached_tokens", out var cached) || cached > input
            || !OptionalCount("total_thought_tokens", out var thoughts)
            || !OptionalCount("total_tool_use_tokens", out var tools) || tools != 0
            || !OptionalCount("total_cache_write_tokens", out var cacheWrites) || cacheWrites != 0
            || !OptionalCount("initial_input_tokens", out var initial) || initial > input
            || !Breakdown(Property(usage, "tool_use_tokens_by_modality"), 0, false, false, out _)
            || !Breakdown(Property(usage, "output_tokens_by_modality"), output, true, false, out _)) return null;
        var total = Property(usage, "total_tokens");
        if ((!Absent(total) && (!Count(total, out var sum) || sum != input + (long)output + thoughts))
            || !NoGrounding(Property(usage, "grounding_tool_count"))) return null;

        var dedicated = GoogleModelIds.IsBatchTranscription(model);
        if (dedicated && (cached > 0 || (model == "gemini-transcribe-1" && thoughts > 0))) return null;
        if (Rates(model, tier, input) is not { } rates || (cached > 0 && rates.Cache is null)) return null;

        if (!Breakdown(Property(usage, "input_tokens_by_modality"), input, !dedicated, true, out var audio)
            || !Breakdown(Property(usage, "cached_tokens_by_modality"), cached, !dedicated, true, out var cachedAudio)) return null;
        if (dedicated) audio = input;

        // Input totals include cache reads; tool input and thinking are separate Interactions counters.
        if (cached == 0) cachedAudio = 0;
        if (audio is { } knownAudio)
        {
            if (cached == input) cachedAudio ??= knownAudio;
            else if (knownAudio == 0) cachedAudio ??= 0;
            else if (knownAudio == input) cachedAudio ??= cached;
            if (cachedAudio is { } ca && (ca > knownAudio || cached - ca > input - knownAudio)) return null;
        }
        if (cached == input) audio ??= cachedAudio;
        if (rates.AudioFactor != 1 && ((input > cached && audio is null) || (cached > 0 && cachedAudio is null))) return null;

        var uncachedAudio = (audio ?? 0L) - (cachedAudio ?? 0L);
        var uncached = input - cached;
        return (uncached + uncachedAudio * (rates.AudioFactor - 1)) * rates.Input
            + (cached + (cachedAudio ?? 0L) * (rates.AudioFactor - 1)) * rates.Cache.GetValueOrDefault()
            + (output + (long)thoughts) * rates.Output;

        bool OptionalCount(string key, out int count)
        {
            var value = Property(usage, key);
            count = 0;
            return Absent(value) || Count(value, out count);
        }
    }

    private static string BareModel(string model) => model.StartsWith("models/", StringComparison.Ordinal) ? model[7..] : model;

    private static bool Absent(JsonElement value) => value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null;

    private static bool Count(JsonElement value, out int count)
    {
        count = 0;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out count) && count >= 0;
    }

    private static bool Breakdown(JsonElement details, int total, bool text, bool audio, out long? audioCount)
    {
        audioCount = null;
        if (Absent(details)) return true;
        if (details.ValueKind != JsonValueKind.Array) return false;
        long sum = 0, audioSum = 0;
        foreach (var detail in details.EnumerateArray())
        {
            if (!Count(Property(detail, "tokens"), out var n)) return false;
            if (n == 0) continue;
            var modality = String(detail, "modality");
            if (audio && string.Equals(modality, "audio", StringComparison.OrdinalIgnoreCase)) audioSum += n;
            else if (!text || !string.Equals(modality, "text", StringComparison.OrdinalIgnoreCase)) return false;
            sum += n;
        }
        audioCount = audioSum;
        return sum == total;
    }

    private static bool NoGrounding(JsonElement value) => Absent(value) || (value.ValueKind == JsonValueKind.Array
        && value.EnumerateArray().All(item => Count(Property(item, "count"), out var count) && count == 0));

    private readonly record struct Rate(decimal Input, decimal Output, decimal? Cache, int AudioFactor = 1);

    // https://aistudio.google.com/docs/pricing — per-token inference only, not cache storage or tools.
    private static Rate? Rates(string model, string tier, int promptTokens)
    {
        var audioFactor = model switch
        {
            "gemini-transcribe-1" or "gemini-3.5-transcribe" when tier == "standard" => 1,
            "gemini-2.5-flash-lite" => 3,
            "gemini-3-flash-preview" or "gemini-3.1-flash-lite" => 2,
            "gemini-3.5-flash-lite" or "gemini-3.6-flash" or "gemini-3.8-flash" or "gemini-robotics-er-2-preview"
                or "gemini-3.1-pro-preview" or "gemini-3.1-pro-preview-customtools"
                or "gemini-4-carbon" or "gemini-4-neon" or "gemini-helium" or "gemini-4-hydrogen" => 1,
            _ => 0 // Unknown IDs and floating aliases are not assigned a rate by similarity.
        };
        if (audioFactor == 0) return null;
        var entry = Property(Property(CatalogRates.Value[tier], $"google/{model}"), "pricing");
        if (ProviderPrices.ReadPair(entry, "input", "output") is not { Input: { } input, Output: { } output }) return null;
        var cache = ProviderPrices.TokenPrice(Property(entry, "input_cache_read"));
        if (promptTokens > 200_000 && model is ("gemini-3.1-pro-preview" or "gemini-3.1-pro-preview-customtools"))
            return new(input * 2m, output * 1.5m, cache * 2m, audioFactor);
        return new(input, output, cache, audioFactor);
    }
}
