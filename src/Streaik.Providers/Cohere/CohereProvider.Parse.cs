using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.Catalog;
using Streaik.ChatCompletions.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class CohereProvider
{
    private static readonly Lazy<JsonObject?> ParseRates = new(() => ProviderCatalog.ReadPricing(Id));

    internal static bool IsParseModel(string model) => model.StartsWith("parse-", StringComparison.OrdinalIgnoreCase);

    private async Task<ChatCompletion> ParseAsync(HttpClient client, ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var messages = Array(Property(JsonSerializer.SerializeToElement(request, Json), "messages"));
        var latest = messages.LastOrDefault(message => String(message, "role") == "user");
        var images = Array(Property(latest, "content")).Select(ParseImage).OfType<string>().ToArray();
        if (images.Length == 0) throw new ProviderRequestException("Attach an image to the latest user message for Cohere Parse.", 422);

        var bodies = new List<JsonElement>();
        var markdown = new List<string>();
        var billed = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var billedPageReports = 0;
        var incomplete = false;
        long? input = null, output = null;
        foreach (var image in images)
        {
            var payload = CopyOptions(request.AdditionalProperties, "model", "document", "messages", "stream");
            payload["model"] = request.Model;
            payload["document"] = new JsonObject { ["type"] = "image_url", ["image_url"] = image };
            payload["output_format"] ??= JsonValue.Create("markdown");
            var body = await NativeHttp.PostAsync<JsonObject, JsonElement>(client, "v2/parse", payload, Auth(), headers, Json, ct);
            bodies.Add(body);
            foreach (var page in Array(Property(body, "pages")))
                if (String(Property(page, "markdown"), "content") is { } text) markdown.Add(text);
            incomplete |= Finish(String(body, "finish_reason"), false) == "length";

            var meta = Property(body, "meta");
            var tokens = Property(meta, "tokens");
            if (ParseTokenCount(tokens, "input_tokens") is { } prompt) input = input.GetValueOrDefault() + prompt;
            if (ParseTokenCount(tokens, "output_tokens") is { } completion) output = output.GetValueOrDefault() + completion;
            if (Property(meta, "billed_units") is { ValueKind: JsonValueKind.Object } units)
                foreach (var unit in units.EnumerateObject())
                    if (unit.Value.ValueKind == JsonValueKind.Number && unit.Value.TryGetDecimal(out var count) && count >= 0)
                    {
                        billed[unit.Name] = billed.GetValueOrDefault(unit.Name) + count;
                        if (unit.Name == "pages") billedPageReports++;
                    }
        }

        // Page billing and token telemetry are separate. Cohere may return only billed pages.
        var total = input.GetValueOrDefault() + output.GetValueOrDefault();
        object? usage = (input.HasValue || output.HasValue) && total <= int.MaxValue
            ? new { prompt_tokens = input ?? 0, completion_tokens = output ?? 0, total_tokens = total } : null;
        var metadata = new JsonObject { ["documents"] = JsonSerializer.SerializeToNode(bodies, Json) };
        if (billed.Count > 0) metadata["billed_units"] = JsonSerializer.SerializeToNode(billed, Json);
        var result = Completion(null, request.Model, string.Join("\n\n", markdown), null, [], [], incomplete ? "length" : "stop",
            usage, JsonSerializer.SerializeToElement(metadata, Json));
        if (billedPageReports == images.Length && PageRate(request.Model) is { } rate)
            result.MetadataExtensions = new() { ["gateway"] = JsonSerializer.SerializeToElement(new { cost = billed["pages"] * rate }, Json) };
        return result;
    }

    private static int? ParseTokenCount(JsonElement tokens, string key)
        => Property(tokens, key) is { ValueKind: JsonValueKind.Number } value && value.TryGetDecimal(out var count)
            && count is >= 0 and <= int.MaxValue && decimal.Truncate(count) == count ? (int)count : null;

    private static decimal? PageRate(string model)
        => ProviderPrices.TokenPrice(JsonSerializer.SerializeToElement(ParseRates.Value?[$"{Id}/{model.ToLowerInvariant()}"]?["pricing"]?["input"], Json));

    private static string? ParseImage(JsonElement part)
    {
        switch (String(part, "type"))
        {
            case "image_url": return ImageUrl(String(Property(part, "image_url"), "url"), null);
            case "file":
                var file = Property(part, "file");
                return ImageUrl(String(file, "file_url") ?? String(file, "file_data"), String(file, "filename"));
            default: return null;
        }
    }

    private static string ImageUrl(string? value, string? filename)
    {
        const string unsupported = "Cohere Parse accepts PNG, JPEG, WebP, and GIF images, not PDFs or other file types. Supply an image URL or inline image data.";
        if (string.IsNullOrWhiteSpace(value)) throw new ProviderRequestException(unsupported, 422);
        if (value.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = value.IndexOf(',');
            if (comma > 12 && comma < value.Length - 1 && value.AsSpan(0, comma).EndsWith(";base64", StringComparison.OrdinalIgnoreCase)
                && value[5..(comma - 7)].ToLowerInvariant() is "image/png" or "image/jpeg" or "image/webp" or "image/gif") return value;
            throw new ProviderRequestException(unsupported, 422);
        }
        // Do not fetch user URLs locally or rewrite signed image URLs.
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.IsWellFormedOriginalString()
            && uri.Scheme is "http" or "https" && uri.Host.Length > 0 && uri.UserInfo.Length == 0
            && !Uri.UnescapeDataString(uri.AbsolutePath).EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)
            && filename?.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) != true) return value;

        // Native file_data also allows raw base64. Identify its image type without decoding the entire attachment.
        Span<byte> header = stackalloc byte[12];
        if (value.Length >= 16 && Convert.TryFromBase64Chars(value.AsSpan(0, 16), header, out var read))
        {
            if (DetectImageType(header[..read]) is { } mime) return $"data:{mime};base64,{value}";
        }
        throw new ProviderRequestException(unsupported, 422);
    }

    private static string? DetectImageType(ReadOnlySpan<byte> bytes)
        => bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1..].StartsWith("PNG\r\n\u001a\n"u8) ? "image/png"
            : bytes.Length >= 3 && bytes[0] == 0xff && bytes[1] == 0xd8 && bytes[2] == 0xff ? "image/jpeg"
            : bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8) ? "image/gif"
            : bytes.Length >= 12 && bytes.StartsWith("RIFF"u8) && bytes[8..].StartsWith("WEBP"u8) ? "image/webp" : null;
}
