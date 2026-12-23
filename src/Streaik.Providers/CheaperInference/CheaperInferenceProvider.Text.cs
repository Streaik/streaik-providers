using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class CheaperInferenceProvider
{
    private readonly BearerTextEndpoints _text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01");

    internal static decimal? BilledCost(Dictionary<string, JsonElement>? fields)
        => BillingAmount(fields?.GetValueOrDefault("billing") ?? default);

    internal static decimal? BilledCost(JsonElement body) => BillingAmount(Property(body, "billing"));

    private static decimal? BillingAmount(JsonElement billing)
        => String(billing, "status") is "settled" or "cached" or "failed" && String(billing, "currency") is null or "USD"
            ? ParseUsd(String(billing, "billed_cost_usd")) : null;

    private static decimal? ParseUsd(string? value)
        => decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var cost) && cost >= 0 ? cost : null;

    internal static decimal? AudioBilledCost(HttpResponseMessage response)
        => response.Headers.TryGetValues("x-ci-billed-cost-usd", out var values) ? ParseUsd(values.FirstOrDefault()) : null;

    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var result = await base.CompleteChatAsync(request, headers, ct);
        if (BilledCost(result.AdditionalProperties) is { } cost)
            (result.MetadataExtensions ??= new())["gateway"] = ReportedProviderCost.Gateway(default, cost);
        return result;
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        var key = ApiKey();
        using var outbound = NativeHttp.Post(ChatEndpointPath, ChatPayload(request, true), Bearer(key), headers, Json, "text/event-stream");
        using var upstream = await NativeHttp.SendAsync(client, outbound, ct);
        var requestId = Header("x-ci-request-id") ?? Header("X-Cheaper-Inference-Request-Id") ?? Header("x-request-id");
        decimal? cost = null;
        ChatCompletionUpdate? usage = null;
        ChatCompletionUsage? measured = null;
        var ended = false;
        var emittedCost = false;
        await foreach (var (_, _, data) in NativeHttp.ReadSseFramesAsync(upstream, ct))
        {
            if (data == "[DONE]") { ended = true; break; }
            var body = JsonSerializer.Deserialize<JsonElement>(data, Json);
            switch (String(body, "type"))
            {
                case "response.cheaper_inference.request":
                case "response.cheaper_inference.receipt":
                    var receipt = Property(body, "cheaper_inference");
                    requestId ??= String(receipt, "request_id");
                    cost ??= BilledCost(receipt);
                    if (usage is not null)
                    {
                        usage.AdditionalProperties = ReportedProviderCost.Chat(usage.AdditionalProperties, cost);
                        emittedCost = cost is not null;
                        yield return usage;
                        usage = null;
                    }
                    // This is a standalone native CI frame, not an OpenAI choice/usage chunk.
                    yield return new ChatCompletionUpdate { AdditionalProperties = body.Deserialize<Dictionary<string, JsonElement>>(Json) };
                    continue;
            }
            var chunk = body.Deserialize<ChatCompletionUpdate>(Json) ?? throw new JsonException("Missing Chat Completions event.");
            measured = chunk.Usage ?? measured;
            if (chunk.Usage is not null && chunk.Choices?.Any() != true) { usage = chunk; continue; }
            if (usage is not null) { yield return usage; usage = null; }
            if (Property(body, "error").ValueKind == JsonValueKind.Object)
            {
                var settled = cost is null ? await ReconcileAsync(requestId, key, ct) : default;
                cost ??= settled.Cost;
                chunk.Usage ??= settled.Usage;
                chunk.AdditionalProperties = ReportedProviderCost.Chat(chunk.AdditionalProperties, cost);
                yield return chunk;
                yield break;
            }
            yield return chunk;
        }
        var ledger = cost is null ? await ReconcileAsync(requestId, key, ct) : default;
        cost ??= ledger.Cost;
        if (usage is not null || cost is not null && !emittedCost)
        {
            // This final internal update carries real ledger measurements when the client did not request usage chunks.
            usage ??= new ChatCompletionUpdate { Choices = [], Usage = measured ?? ledger.Usage };
            usage.AdditionalProperties = ReportedProviderCost.Chat(usage.AdditionalProperties, cost);
            yield return usage;
        }
        if (!ended) throw new IOException("Cheaper Inference Chat Completions ended without a terminal event.");

        string? Header(string header) => upstream.Headers.TryGetValues(header, out var values) ? values.FirstOrDefault() : null;
    }

    private async Task<(decimal? Cost, ChatCompletionUsage? Usage)> ReconcileAsync(string? requestId, string key, CancellationToken ct)
    {
        if (!Guid.TryParseExact(requestId, "D", out var id)) return default;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            using var client = CreateClient();
            var result = await NativeHttp.GetAsync<JsonElement>(client, $"usage/requests?request_ids={id:D}", Bearer(key), timeout.Token);
            foreach (var row in Array(Property(result, "data")))
                if (Guid.TryParse(String(row, "request_id"), out var returned) && returned == id && String(row, "currency") == "USD")
                    return (BilledCost(row), Int(row, "prompt_tokens") is >= 0 and var input
                        && Int(row, "completion_tokens") is >= 0 and var output && Int(row, "total_tokens") is > 0 and var total
                        ? new() { PromptTokens = input, CompletionTokens = output, TotalTokens = total } : null);
        }
        catch (Exception error) when (!ct.IsCancellationRequested && error is HttpRequestException or JsonException or IOException or OperationCanceledException)
        {
            // Inference still succeeds if settlement is unavailable or the key lacks usage:read.
        }
        return default;
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var result = await _text.CreateResponseAsync(request, headers, ct);
        AttachResponseCost(result, BilledCost(result.AdditionalProperties));
        return result;
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var part in _text.StreamResponseAsync(request, headers, ct))
        {
            var response = part switch { ResponseCompleted complete => complete.Response, ResponseIncompleteEvent incomplete => incomplete.Response, _ => null };
            if (response is not null) AttachResponseCost(response, BilledCost(response.AdditionalProperties) ?? BilledCost(part.AdditionalProperties));
            yield return part;
        }
    }

    private static void AttachResponseCost(ResponseResult response, decimal? cost)
    {
        if (cost is { } amount) (response.Metadata ??= new())["gateway"] = ReportedProviderCost.Gateway(default, amount);
    }

    public async Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var result = await _text.CreateMessageAsync(request, headers, ct);
        result.Metadata = ReportedProviderCost.Attach(result.Metadata, BilledCost(result.AdditionalProperties));
        return result;
    }

    public async IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        decimal? cost = null;
        await foreach (var part in _text.StreamMessageAsync(request, headers, ct))
        {
            if (part.Type == "message_delta") cost = BilledCost(part.AdditionalProperties) ?? cost;
            if (part.Type is "message_delta" or "message_stop") part.Metadata = ReportedProviderCost.Attach(part.Metadata, cost);
            yield return part;
        }
    }
}
