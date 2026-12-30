using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.ProviderModelJson;
using static Streaik.Providers.ReportedProviderCost;

namespace Streaik.Providers;

internal sealed partial class WaibeeProvider
{
    protected override ModelPricing? Pricing(JsonElement model)
    {
        var rates = Property(model, "pricing");
        var output = String(model, "model_class") == "embedding" ? 0m : Amount(Property(rates, "completion"));
        return Amount(Property(rates, "prompt")) is { } input && output is { } price
            ? new() { Input = input, Output = price, InputCacheRead = Amount(Property(rates, "input_cache_read")),
                InputCacheWrite = Amount(Property(rates, "input_cache_write")) } : null;
    }

    internal async Task<decimal?> EstimateAsync(string model, JsonElement usage, string protocol, CancellationToken ct)
    {
        var chat = protocol == "chat";
        var messages = protocol == "messages";
        var embedding = protocol == "embedding";
        var input = ReadInt32(usage, chat || embedding ? "prompt_tokens" : "input_tokens");
        var output = embedding ? 0 : ReadInt32(usage, chat ? "completion_tokens" : "output_tokens");
        if (input is not >= 0 || output is not >= 0 || string.IsNullOrWhiteSpace(model)) return null;
        if ((chat || embedding || protocol == "responses") && ReadInt32(usage, "total_tokens") != (long)input + output) return null;
        var tools = Property(usage, "server_tool_use");
        if (tools.ValueKind == JsonValueKind.Object && tools.EnumerateObject().Any(x => ReadInt32(tools, x.Name) != 0)) return null;

        var details = Property(usage, chat ? "prompt_tokens_details" : "input_tokens_details");
        var generated = Property(usage, chat ? "completion_tokens_details" : "output_tokens_details");
        var read = messages ? Optional(usage, "cache_read_input_tokens") : Optional(details, "cached_tokens");
        var writes = messages ? Optional(usage, "cache_creation_input_tokens") : Optional(details, "cache_write_tokens");
        var split = Property(usage, "cache_creation");
        var hourly = Optional(split, "ephemeral_1h_input_tokens");
        var uncached = messages ? input.Value : (long)input.Value - read - writes;
        if (uncached < 0 || read < 0 || writes < 0 || hourly < 0 || hourly > writes ||
            split.ValueKind == JsonValueKind.Object && Optional(split, "ephemeral_5m_input_tokens") != writes - hourly) return null;

        using var lookup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lookup.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            var kind = embedding || protocol == "decision" ? protocol : "chat";
            var rows = Property(await FetchModelsAsync(ApiKey(), lookup.Token), "data");
            var row = Array(rows).FirstOrDefault(x => String(x, "id") == model && String(x, "model_class") == kind);
            var rates = Property(row, "pricing");
            if (rates.ValueKind != JsonValueKind.Object) return null;
            decimal? Rate(string key) => Amount(Property(rates, key));
            decimal? Charge(long count, string key) => count == 0 ? 0m : count * Rate(key);
            // A total write count alone cannot identify the correct TTL if two prices exist.
            if (writes > 0 && split.ValueKind != JsonValueKind.Object && Rate("input_cache_write_1h") is { } hour
                && hour != Rate("input_cache_write")) return null;
            decimal? cost = Charge(uncached, "prompt") + Charge(read, "input_cache_read")
                + Charge(writes - hourly, "input_cache_write") + Charge(hourly, "input_cache_write_1h");
            if (rates.TryGetProperty("request", out _)) cost += Rate("request");
            var regular = output.Value;
            foreach (var (key, counter) in new[] { ("internal_reasoning", "reasoning_tokens"), ("audio", "audio_tokens"), ("image", "image_tokens") })
            {
                if (!rates.TryGetProperty(key, out _)) continue;
                if (ReadInt32(generated, counter) is not { } count || count < 0 || count > regular) return null;
                regular -= count;
                cost += Charge(count, key);
            }
            return cost + Charge(regular, "completion");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or IOException or JsonException or OperationCanceledException or OverflowException or ProviderRequestException)
        {
            // A failed rate lookup must not discard a successful inference.
            return null;
        }

        static int Optional(JsonElement value, string field) => Property(value, field).ValueKind == JsonValueKind.Undefined ? 0 : ReadInt32(value, field) ?? -1;
    }
}
