using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class ModelRushRegistration
{
    public static IServiceCollection AddModelRush(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ModelRushProvider.Id, "https://api.modelrush.ai/v1/");
        PublicMediaDelivery.AddClient(services, ModelRushProvider.Assets);
        InferenceResponseHeaders.Register(services, ModelRushProvider.Id, "X-Request-Id", "X-ModelRush-Region");
        return services.AddProvider<ModelRushProvider>(ModelRushProvider.Id, "Idempotency-Key", "X-ModelRush-Region");
    }
}

internal sealed partial class ModelRushProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id, errorCode: Code), INativeChatOptionsProvider, IImageModelRoutingProvider, IVideoProvider,
      ISpeechProvider, ITranscriptionProvider, INativeAudioTranscriptionProvider
{
    internal const string Id = "modelrush", Assets = "modelrush-assets";
    private readonly CompatibleTranscriptionEndpoints transcripts = new(clients, credentials, Id, path: "audio/transcriptions",
        includeResponseMetadata: true, batchResponseFormat: null, sanitizeResponseMetadata: true, legacyMetadata: true, errorCode: Code);
    private JsonElement? catalog, prices;
    private string? routedRegion;
    public bool UsesScopedChatOptions => true;
    protected override bool AcceptChatOptionEnvelopes => true;
    private static string? Code(JsonElement body) => String(Property(body, "error"), "code");

    private static bool Excluded(string model) => model.Equals("modelrush/wan-animate", StringComparison.OrdinalIgnoreCase)
        || model.Equals("wan-animate", StringComparison.OrdinalIgnoreCase);

    private static string? TypeOf(JsonElement operation) => String(operation, "api_type") switch
    {
        "chat-completions" => "language", "image-generation" or "image-editing" => "image", "video-generation" => "video",
        "text-to-speech" => "speech", "audio-transcription" => "transcription", _ => null
    };

    private async Task<IEnumerable<JsonElement>> ModelsAsync(CancellationToken ct)
    {
        catalog ??= await FetchModelsAsync(ApiKey(), ct);
        return Array(Property(catalog.Value, "data")).Where(row => String(row, "id") is { Length: > 0 } id && !Excluded(id)
            && String(row, "gateway_status") is null or "live");
    }

    private async Task<IEnumerable<JsonElement>> OperationsAsync(string model, CancellationToken ct)
    {
        if (Excluded(model)) throw new ProviderRequestException("Wan Animate requires explicit signed quote approval.", 422);
        return (await ModelsAsync(ct)).Where(row => String(row, "id") == model).SelectMany(row => Array(Property(row, "operations")));
    }

    private async Task<JsonElement> RequireAsync(string model, string api, CancellationToken ct)
    {
        var op = (await OperationsAsync(model, ct)).FirstOrDefault(o => String(o, "api_type") == api);
        if (op.ValueKind != JsonValueKind.Object) throw new ProviderRequestException($"ModelRush model is not enabled for {api}.", 422);
        return op;
    }

    internal async Task<string?> ResolveAsync(string model, CancellationToken ct)
    {
        var types = (await OperationsAsync(model, ct)).Select(TypeOf).OfType<string>().ToArray();
        return types.Contains("language") ? "language" : types.FirstOrDefault();
    }

    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct) => await ResolveAsync(model, ct) == "image";

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        var seen = new HashSet<(string, string)>();
        foreach (var row in await ModelsAsync(ct))
        {
            var model = String(row, "id")!;
            foreach (var op in Array(Property(row, "operations")))
            {
                if (TypeOf(op) is not { } type || !seen.Add((model, type))) continue;
                var limits = Property(op, "limits");
                int? Limit(string name) => Property(limits, name) is { ValueKind: JsonValueKind.Number } n && n.TryGetInt32(out var count) && count > 0 ? count : null;
                yield return new() { Id = model, Name = model, OwnedBy = String(row, "owned_by") ?? Id, Type = type,
                    ContextWindow = Limit("contextWindowTokens"), MaxTokens = Limit("maxOutputTokens"),
                    Pricing = type == "language" ? await RatesAsync(model, null, ct) : null };
            }
        }
    }

    private async Task<JsonElement> PricesAsync(CancellationToken ct)
    {
        if (prices is { } stored) return stored;
        using var client = CreateClient();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            prices = await NativeHttp.GetAsync<JsonElement>(client, "https://modelrush.ai/api/model-pricing", Bearer(ApiKey()), budget.Token);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or IOException or OperationCanceledException)
        {
            prices = default(JsonElement);
        }
        return prices.Value;
    }

    private static string? ResponseRegion(HttpResponseMessage response) => response.Headers.TryGetValues("X-ModelRush-Region", out var values)
        ? values.FirstOrDefault() : null;

    protected override Action<object, HttpResponseMessage> ObserveTextResponse => (value, response) =>
    {
        var fields = value switch
        {
            ChatCompletion result => result.AdditionalProperties,
            ChatCompletionUpdate update => update.AdditionalProperties,
            _ => null
        };
        routedRegion = fields?.GetValueOrDefault("modelrush_region") is { ValueKind: JsonValueKind.String } region
            ? region.GetString() : ResponseRegion(response) ?? routedRegion;
    };

    internal Task<ModelPricing?> TurnRatesAsync(string model, CancellationToken ct) => RatesAsync(model, routedRegion, ct);

    // Never choose an arbitrary deployment when the price varies by region. Evaluation rates are not billed.
    private async Task<ModelPricing?> RatesAsync(string model, string? region, CancellationToken ct)
    {
        ModelPricing? result = null;
        foreach (var row in Array(Property(await PricesAsync(ct), "models")))
        {
            if (String(row, "modelId") != model || region != null && String(row, "region") != region) continue;
            if (String(row, "currency") != "USD" || Micro(row, "inputMicrousdPerMillion") / 1_000_000m is not { } input
                || Micro(row, "outputMicrousdPerMillion") / 1_000_000m is not { } output
                || result is not null && (result.Input != input || result.Output != output)) return null;
            result = new() { Input = input, Output = output };
        }
        return result;
    }

    private static decimal? Micro(JsonElement row, string field) => Property(row, "billingEnabled").ValueKind switch
    {
        JsonValueKind.False => 0m,
        JsonValueKind.True when Property(row, field) is { ValueKind: JsonValueKind.Number } n
            && n.TryGetInt64(out var value) && value >= 0 => value / 1_000_000m,
        _ => null
    };

    private async Task<decimal?> UnitRateAsync(string model, string api, string unit, string? region, CancellationToken ct)
    {
        decimal? rate = null;
        foreach (var row in Array(Property(await PricesAsync(ct), "operations")))
        {
            if (String(row, "modelId") != model || String(row, "apiType") != api || region != null && String(row, "region") != region) continue;
            if (String(row, "billingUnit") != unit
                || Micro(row, "customerRateMicrousd") is not { } value || rate != null && rate != value) return null;
            rate = value;
        }
        return rate;
    }

    protected override async Task<string> ResolveChatEndpointAsync(ChatCompletionOptions request, CancellationToken ct)
    {
        await RequireAsync(request.Model, "chat-completions", ct);
        routedRegion = null;
        return "chat/completions";
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await RequireAsync(request.Model, "text-to-speech", ct);
        var body = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        body.Remove("stream_format");
        using var client = CreateClient();
        using var message = NativeHttp.Post("audio/speech", body, Bearer(ApiKey()), headers, Json, "audio/*");
        using var response = await NativeHttp.SendAsync(client, message, ct, errorCode: Code);
        var rate = await UnitRateAsync(request.Model, "text-to-speech", "character", ResponseRegion(response), ct);
        var cost = request.Input is { Length: > 0 } input && input.All(char.IsAscii) ? rate * input.Length : null;
        return SpeechProviderResponse.TakeAudio(response, body, ReportedProviderCost.Attach(null, cost));
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await RequireAsync(model, "audio-transcription", ct);
        return await transcripts.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);
    }

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request["stream"] == "true") throw new ProviderRequestException("ModelRush transcription is batch only.", 422);
        await RequireAsync(model, "audio-transcription", ct);
        return await transcripts.NativeAsync(model, request, headers, ct);
    }
}
