using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.EdenAI;

public static class EdenAIRegistration
{
    public static IServiceCollection AddEdenAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, EdenAIProvider.Id, "https://api.edenai.run/v3/");
        PublicMediaDelivery.AddClient(services, EdenAIProvider.Assets);
        return services.AddProvider<EdenAIProvider>(EdenAIProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class EdenAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), IResponsesProvider, IMessagesProvider, INativeChatOptionsProvider
{
    internal const string Id = "edenai";
    internal const string Assets = "edenai-assets";
    private const string SmartRoutingModel = "@edenai";
    private readonly BearerTextEndpoints _text = new(clients, credentials, Id,
        defaultAnthropicVersion: "2023-06-01", messagesPath: "v1/messages");

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var result = await _text.CreateResponseAsync(request, headers, ct);
        AddResponseCost(result, null);
        return result;
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var part in _text.StreamResponseAsync(request, headers, ct))
        {
            if (part is ResponseCompleted { Response: { } result } complete) AddResponseCost(result, complete.AdditionalProperties);
            yield return part;
        }
    }

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.StreamMessageAsync(request, headers, ct);

    private static void AddResponseCost(ResponseResult result, Dictionary<string, JsonElement>? terminal)
    {
        var cost = ReportedProviderCost.Amount(terminal?.GetValueOrDefault("cost") ?? default)
            ?? ReportedProviderCost.Amount(result.AdditionalProperties?.GetValueOrDefault("cost") ?? default);
        if (cost is not { } amount) return;
        var prior = result.Metadata?.GetValueOrDefault("gateway");
        (result.Metadata ??= [])["gateway"] = ReportedProviderCost.Gateway(prior is JsonElement json ? json : JsonSerializer.SerializeToElement(prior), amount);
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { Length: > 0 } key || string.IsNullOrWhiteSpace(key)) yield break;
        foreach (var (path, type) in new[] { ("models", "language"), ("images/models", "image"),
            ("audio/speech/models", "speech"), ("audio/transcriptions/models", "transcription") })
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in await ModelsAsync(path, key, ct))
            {
                if (String(item, "id") is not { Length: > 0 } model || !seen.Add(model)) continue;
                var price = Property(item, "pricing");
                var input = ReportedProviderCost.Amount(Property(price, "input_cost_per_token"));
                var output = ReportedProviderCost.Amount(Property(price, "output_cost_per_token"));
                yield return new Model
                {
                    Id = model, Name = String(item, "model_name") ?? model, OwnedBy = String(item, "owned_by") ?? "EdenAI", Type = type,
                    Created = ProviderModelJson.ReadCreated(item), Description = String(item, "description"),
                    ContextWindow = Property(item, "context_length") is { ValueKind: JsonValueKind.Number } context && context.TryGetInt32(out var length) ? length : null,
                    Pricing = input is null && output is null ? null : new ModelPricing { Input = input ?? 0, Output = output ?? 0 }
                };
            }
            if (type == "language" && seen.Add(SmartRoutingModel))
                yield return new Model { Id = SmartRoutingModel, Name = "Eden AI Smart routing", Type = type, OwnedBy = "EdenAI",
                    Description = "Let the Eden AI router automatically select the best available model." };
        }
    }

    private async Task<JsonElement.ArrayEnumerator> ModelsAsync(string path, string key, CancellationToken ct)
    {
        using var client = CreateClient();
        var result = await NativeHttp.GetAsync<JsonElement>(client, path, Bearer(key), ct);
        var data = Property(result, "data");
        if (data.ValueKind != JsonValueKind.Array) throw new JsonException("EdenAI did not return a model list.");
        return data.EnumerateArray();
    }

    private static string RequireText(string? value, string name) => !string.IsNullOrWhiteSpace(value) ? value
        : throw new ProviderRequestException($"EdenAI requires {name}.");

    private static Dictionary<string, JsonElement> Metadata(JsonElement native, decimal? cost)
    {
        var metadata = new Dictionary<string, JsonElement> { [Id] = native };
        if (cost is { } amount) metadata["gateway"] = ReportedProviderCost.Gateway(default, amount);
        return metadata;
    }
}
