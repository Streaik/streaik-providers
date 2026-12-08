using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Blade;

public static class BladeRegistration
{
    public static IServiceCollection AddBlade(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, BladeProvider.Id, "https://api.models.blade.sh/v1/");
        PublicMediaDelivery.AddClient(services, BladeProvider.Delivery);
        services.AddScoped<BladeNativeClient>();
        return services.AddProvider<BladeProvider>(BladeProvider.Id);
    }
}

// Blade operations without an equivalent in the gateway's public contracts.
public sealed class BladeNativeClient(IHttpClientFactory clients, IProviderCredentials credentials)
{
    private static readonly Dictionary<string, string> NoHeaders = [];

    public Task<JsonElement> DetectAsync(string image, string model, CancellationToken ct = default)
        => SendAsync(HttpMethod.Post, "detect", new { image, model }, ct);

    public Task<JsonElement> ParseAsync(string image, string model, int? maxNewTokens = null,
        IReadOnlyList<IReadOnlyList<double>>? tableBboxes = null, CancellationToken ct = default)
    {
        var body = new Dictionary<string, object> { ["image"] = image, ["model"] = model };
        if (maxNewTokens is { } count) body["max_new_tokens"] = count;
        if (tableBboxes is not null) body["table_bboxes"] = tableBboxes;
        return SendAsync(HttpMethod.Post, "parse", body, ct);
    }

    public Task<JsonElement> CompletionsAsync(JsonElement request, CancellationToken ct = default)
        => SendAsync(HttpMethod.Post, "completions", request, ct);

    public Task<JsonElement> ListVideoJobsAsync(CancellationToken ct = default)
        => SendAsync(HttpMethod.Get, "video/generations", null, ct);

    public Task<JsonElement> CancelVideoJobAsync(string jobId, CancellationToken ct = default)
        => SendAsync(HttpMethod.Post, $"video/generations/{JobSegment(jobId)}/cancel", null, ct);

    internal static string JobSegment(string value)
        => !string.IsNullOrWhiteSpace(value) && value.Length <= 512 && value is not ("." or "..")
            && !value.Any(ch => char.IsControl(ch) || ch is '/' or '\\' or '%')
            ? Uri.EscapeDataString(value) : throw new ProviderRequestException("Invalid Blade video job id.");

    internal async Task<JsonElement> SendAsync(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var client = clients.CreateClient(BladeProvider.Id);
        var key = RequiredKey(credentials, BladeProvider.Id);
        using var response = await MediaHttp.SendAsync(client, method, path,
            body is null ? null : JsonContent.Create(body, options: Json), "Bearer", key, NoHeaders, ct);
        return NativeMediaOptions.SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key);
    }
}

internal sealed partial class BladeProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "blade";
    internal const string Delivery = "blade-delivery";
    private readonly BearerTextEndpoints text = new(clients, credentials, Id);

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamResponseAsync(request, headers, ct);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { Length: > 0 } key || string.IsNullOrWhiteSpace(key)) yield break;
        var result = await FetchModelsAsync(key, ct);
        foreach (var item in Array(result.ValueKind == JsonValueKind.Array ? result : Property(result, "data")))
        {
            if (String(item, "id") is not { Length: > 0 } id) continue;
            if (id.StartsWith(Id + "/", StringComparison.OrdinalIgnoreCase)) id = id[(Id.Length + 1)..];
            if (id.Length == 0) continue;
            var input = Strings(item, "input_modalities").ToHashSet(StringComparer.OrdinalIgnoreCase);
            var audioToText = !input.Contains("text") && (input.Contains("audio") || input.Contains("speech"));
            var tags = Strings(item, "supported_parameters").Concat(Strings(item, "parameters")).Select(x => "parameter:" + x)
                .Concat(Strings(item, "capabilities").Select(x => "capability:" + x)).Distinct().ToArray();
            var types = Strings(item, "output_modalities").Concat(Strings(item, "modalities"))
                .Concat(Strings(item, "capabilities")).Concat(Strings(item, "supported_modalities")).Append(String(item, "type") ?? "")
                .Select(value => TypeOf(value, audioToText)).OfType<string>().Distinct().DefaultIfEmpty("language");
            foreach (var type in types)
                yield return new() { Id = id, Name = String(item, "name") ?? id, Type = type,
                    OwnedBy = String(item, "owned_by") ?? String(item, "ownedBy") ?? Id, Description = String(item, "description"),
                    Created = ProviderModelJson.ReadCreated(item), Pricing = Pricing(item), Tags = tags,
                    ContextWindow = Integer(item, "context_length") ?? Integer(item, "context_window") ?? Integer(item, "max_input_tokens"),
                    MaxTokens = Integer(item, "max_output_tokens") ?? Integer(item, "max_completion_tokens") };
        }
    }

    protected override ModelPricing? Pricing(JsonElement model)
    {
        var pricing = Property(model, "pricing");
        decimal? Price(string name) => ProviderPrices.TokenPrice(Property(pricing, name));
        var input = Price("input") ?? Price("prompt");
        var output = Price("output") ?? Price("completion");
        return (input is null && output is null) || input < 0 || output < 0 ? null : new()
        {
            Input = input ?? 0, Output = output ?? 0, InputCacheRead = Price("input_cache_read"), InputCacheWrite = Price("input_cache_write")
        };
    }

    private static int? Integer(JsonElement item, string name)
        => Property(item, name) is { ValueKind: JsonValueKind.Number } p && p.TryGetInt32(out var value) ? value : null;

    private static IEnumerable<string> Strings(JsonElement item, string name)
        => Array(Property(item, name)).Where(value => value.ValueKind == JsonValueKind.String)
            .Select(value => value.GetString()).OfType<string>().Where(value => !string.IsNullOrWhiteSpace(value));

    private static string? TypeOf(string value, bool audioToText) => value.ToLowerInvariant() switch
    {
        "text" => audioToText ? "transcription" : "language",
        "chat" or "responses" or "language" => "language",
        "speech" or "audio" => "speech",
        "transcription" or "audio_transcription" => "transcription",
        "image" => "image", "video" => "video", "embedding" or "embeddings" => "embedding",
        "rerank" or "reranking" => "reranking", "decision" or "decisions" => "decision", _ => null
    };
}
