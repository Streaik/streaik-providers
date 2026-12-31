using System.Text.Json;
using System.Text.Json.Nodes;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal static class ReportedProviderCost
{
    // A native echo of request metadata is not evidence that the upstream billed this request.
    internal static void RemoveEcho(object result, HttpResponseMessage response)
    {
        switch (result)
        {
            case ChatCompletions.Models.ChatCompletion chat:
                chat.Metadata?.Remove("gateway");
                chat.MetadataExtensions?.Remove("gateway");
                break;
            case ChatCompletions.Models.ChatCompletionUpdate part when part.AdditionalProperties?.GetValueOrDefault("metadata") is { ValueKind: JsonValueKind.Object } meta && meta.TryGetProperty("gateway", out _):
                var fields = JsonObject.Create(meta)!;
                fields.Remove("gateway");
                part.AdditionalProperties["metadata"] = JsonSerializer.SerializeToElement(fields);
                break;
            case Messages.MessagesResponse message: message.Metadata?.Remove("gateway"); break;
            case Messages.MessageStreamPart frame:
                frame.Metadata?.Remove("gateway");
                frame.Message?.Metadata?.Remove("gateway");
                break;
            case Responses.ResponseResult value: value.Metadata?.Remove("gateway"); break;
            case Responses.Streaming.ResponseCreated created: created.Response.Metadata?.Remove("gateway"); break;
            case Responses.Streaming.ResponseInProgress progress: progress.Response.Metadata?.Remove("gateway"); break;
            case Responses.Streaming.ResponseCompleted completed: completed.Response.Metadata?.Remove("gateway"); break;
            case Responses.Streaming.ResponseIncompleteEvent incomplete: incomplete.Response.Metadata?.Remove("gateway"); break;
            case Responses.Streaming.ResponseFailed failed: failed.Response.Metadata?.Remove("gateway"); break;
        }
    }

    public static decimal? Amount(JsonElement value) => ProviderPrices.TokenPrice(value) is >= 0 and var amount ? amount : null;

    public static JsonElement Gateway(JsonElement prior, decimal amount)
    {
        if (prior.ValueKind == JsonValueKind.Object && Amount(Property(prior, "cost")) is not null) return prior;
        if (prior.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null or JsonValueKind.Undefined)) return prior;
        var gateway = prior.ValueKind == JsonValueKind.Object ? JsonObject.Create(prior)! : new JsonObject();
        gateway["cost"] = amount;
        return JsonSerializer.SerializeToElement(gateway);
    }

    public static Dictionary<string, JsonElement>? Chat(Dictionary<string, JsonElement>? fields, decimal? cost)
    {
        if (cost is not { } amount) return fields;
        var prior = fields?.GetValueOrDefault("metadata") ?? default;
        if (prior.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null or JsonValueKind.Undefined)) return fields;
        var metadata = prior.ValueKind == JsonValueKind.Object ? prior.Deserialize<Dictionary<string, JsonElement>>()! : new();
        (fields ??= [])["metadata"] = JsonSerializer.SerializeToElement(Attach(metadata, amount));
        return fields;
    }

    public static Dictionary<string, JsonElement>? Attach(Dictionary<string, JsonElement>? metadata, decimal? cost)
    {
        if (cost is { } amount)
        {
            metadata ??= [];
            metadata["gateway"] = Gateway(metadata.GetValueOrDefault("gateway"), amount);
        }
        return metadata;
    }
}
