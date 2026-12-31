using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class AIANDProvider
{
    internal static decimal? Usd(string? currency, string? cost)
        => string.Equals(currency, "usd", StringComparison.OrdinalIgnoreCase) && decimal.TryParse(cost,
            NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent | NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture, out var value) && value >= 0 ? value : null;

    private static string? Header(HttpResponseMessage response, string name)
        => response.Headers.TryGetValues(name, out var values) && values.Count() == 1 ? values.First() : null;

    internal static decimal? HeaderCost(HttpResponseMessage response)
        => Usd(Header(response, "X-Cost-Currency"), Header(response, "X-Cost"));

    private static Dictionary<string, JsonElement> Receipt(Func<string, string?> header, JsonElement? trailer = null)
    {
        var metrics = new Dictionary<string, object>();
        if (header("X-Request-ID") is { Length: > 0 } id) metrics["request_id"] = id;
        decimal? cost;
        if (trailer is { } frame)
        {
            cost = Usd(String(frame, "currency"), Property(frame, "cost").ToString());
            foreach (var key in new[] { "tokens", "ttft_ms", "inference_ms" })
                if (Property(frame, key) is { ValueKind: JsonValueKind.Number or JsonValueKind.Object } field) metrics[key] = field;
        }
        else
        {
            cost = Usd(header("X-Cost-Currency"), header("X-Cost"));
            if (long.TryParse(header("X-Inference-Ms"), out var ms) && ms >= 0) metrics["inference_ms"] = ms;
        }
        var metadata = new Dictionary<string, JsonElement>();
        if (metrics.Count != 0) metadata[Id] = JsonSerializer.SerializeToElement(metrics);
        return ReportedProviderCost.Attach(metadata, cost)!;
    }

    private static void Observe(object value, HttpResponseMessage response)
    {
        ReportedProviderCost.RemoveEcho(value, response);
        if (value is MessageStreamPart) return; // Messages has no metrics trailer.
        var receipt = Receipt(name => Header(response, name));
        switch (value)
        {
            case ChatCompletion chat: chat.MetadataExtensions = Merge(chat.MetadataExtensions, receipt); break;
            case MessagesResponse message: message.Metadata = Merge(message.Metadata, receipt); break;
            case ResponseResult result: Apply(result, receipt); break;
        }
    }

    private static Dictionary<string, JsonElement> Merge(Dictionary<string, JsonElement>? metadata, Dictionary<string, JsonElement> receipt)
    {
        metadata ??= [];
        metadata.Remove("gateway"); // Never trust a cost echoed from the request.
        foreach (var (key, value) in receipt) metadata[key] = value;
        return metadata;
    }

    private static void Apply(ResponseResult result, Dictionary<string, JsonElement> receipt)
    {
        result.Metadata?.Remove("gateway");
        foreach (var (key, value) in receipt) (result.Metadata ??= [])[key] = value;
    }

    // The trailer belongs to this HTTP response, not the completion ID. Never share it between enumerators.
    private async IAsyncEnumerable<T> StreamWithMetrics<T>(string path, object payload, IReadOnlyDictionary<string, string> headers,
        JsonSerializerOptions json, [EnumeratorCancellation] CancellationToken ct) where T : class
    {
        using var client = CreateClient();
        using var request = NativeHttp.Post(path, payload, Bearer(ApiKey()), headers, json, "text/event-stream");
        using var response = await NativeHttp.SendAsync(client, request, ct);
        T? last = null;
        var terminal = false;
        var seen = false;
        JsonElement metrics = default;
        await foreach (var (name, data) in NativeHttp.ReadNamedSseAsync(response, ct))
        {
            if (name == "metrics")
            {
                if (!terminal || seen) { metrics = default; continue; }
                seen = true;
                try { metrics = JsonSerializer.Deserialize<JsonElement>(data); }
                catch (JsonException) { /* Optional receipt; the native result is still valid. */ }
                continue;
            }
            if (data == "[DONE]") { terminal |= typeof(T) == typeof(ChatCompletionUpdate); continue; }
            if (terminal) continue;
            var part = JsonSerializer.Deserialize<T>(data, json) ?? throw new JsonException("Missing ai& event.");
            ReportedProviderCost.RemoveEcho(part, response);
            if (last is not null) { yield return last; last = null; }
            if (part is ChatCompletionUpdate chat)
            {
                if (chat.Usage is not null || chat.Choices?.Any(c => c.FinishReason is not null) == true) { last = part; continue; }
            }
            if (part is ResponseCompleted or ResponseIncompleteEvent or ResponseFailed or ResponseError)
            {
                last = part;
                terminal = true;
                continue;
            }
            yield return part;
        }
        if (!terminal) throw new IOException("ai& stream ended before completion.");
        var receipt = Receipt(name => Header(response, name), metrics);
        switch (last)
        {
            case ChatCompletionUpdate chat:
                var prior = chat.AdditionalProperties?.GetValueOrDefault("metadata");
                var metadata = prior is { ValueKind: JsonValueKind.Object } obj ? obj.Deserialize<Dictionary<string, JsonElement>>() : null;
                (chat.AdditionalProperties ??= [])["metadata"] = JsonSerializer.SerializeToElement(Merge(metadata, receipt));
                break;
            case ResponseCompleted completed: Apply(completed.Response, receipt); break;
            case ResponseIncompleteEvent incomplete: Apply(incomplete.Response, receipt); break;
        }
        if (last is not null) yield return last;
    }
}
