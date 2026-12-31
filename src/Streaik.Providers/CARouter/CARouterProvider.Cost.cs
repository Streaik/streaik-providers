using System.Globalization;
using System.Text.Json;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.CARouter;

internal sealed partial class CARouterProvider
{
    private const string CostHeader = "x-carouter-cost";
    protected override Action<object, HttpResponseMessage> ObserveTextResponse => ObserveCost;
    protected override Action<string, HttpResponseMessage> ObserveChatComment => ObserveComment;

    private static decimal? ParseCost(string? value)
        => decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var cost) && cost >= 0 ? cost : null;

    internal static decimal? BilledCost(JsonElement body, IReadOnlyDictionary<string, string?>? headers)
        => ReportedProviderCost.Amount(Property(Property(body, "usage"), "cost")) ?? ParseCost(headers?.GetValueOrDefault(CostHeader));

    protected override Dictionary<string, string?> EmbeddingResponseHeaders(Dictionary<string, string?> headers)
    {
        var result = base.EmbeddingResponseHeaders(headers);
        if (ParseCost(headers.GetValueOrDefault(CostHeader)) is { } cost) result[CostHeader] = cost.ToString(CultureInfo.InvariantCulture);
        return result;
    }

    // Streaming receipts carry the same header as an SSE comment. Keep it local to this response.
    private static void ObserveComment(string comment, HttpResponseMessage response)
    {
        if (comment.StartsWith(CostHeader + ":", StringComparison.OrdinalIgnoreCase)
            && ParseCost(comment[(CostHeader.Length + 1)..]) is { } amount && !response.Headers.Contains(CostHeader))
            response.Headers.Add(CostHeader, amount.ToString(CultureInfo.InvariantCulture));
    }

    private static void ObserveCost(object value, HttpResponseMessage response)
    {
        ReportedProviderCost.RemoveEcho(value, response);
        decimal? Cost(Dictionary<string, JsonElement>? usage) => ReportedProviderCost.Amount(usage?.GetValueOrDefault("cost") ?? default)
            ?? (response.Headers.TryGetValues(CostHeader, out var values) ? ParseCost(values.FirstOrDefault()) : null);

        switch (value)
        {
            case ChatCompletion chat:
                chat.MetadataExtensions = ReportedProviderCost.Attach(chat.MetadataExtensions, Cost(chat.Usage?.AdditionalProperties));
                break;
            case ChatCompletionUpdate chunk when chunk.Usage is not null || chunk.Choices?.Any(c => c.FinishReason is not null) == true:
                chunk.AdditionalProperties = ReportedProviderCost.Chat(chunk.AdditionalProperties, Cost(chunk.Usage?.AdditionalProperties));
                break;
            case MessagesResponse message:
                message.Metadata = ReportedProviderCost.Attach(message.Metadata, Cost(message.Usage?.AdditionalProperties));
                break;
            case MessageStreamPart { Type: "message_delta" } part:
                part.Metadata = ReportedProviderCost.Attach(part.Metadata, Cost(part.Usage?.AdditionalProperties));
                break;
            case ResponseResult result: Attach(result); break;
            case ResponseCompleted completed: Attach(completed.Response); break;
            case ResponseIncompleteEvent incomplete: Attach(incomplete.Response); break;
        }

        void Attach(ResponseResult result)
        {
            var cost = result.Usage is JsonElement raw ? ReportedProviderCost.Amount(Property(raw, "cost")) ?? Cost(null)
                : Cost(result.NormalizedUsage?.AdditionalProperties);
            if (cost is { } amount) (result.Metadata ??= new())["gateway"] = ReportedProviderCost.Gateway(default, amount);
        }
    }
}
