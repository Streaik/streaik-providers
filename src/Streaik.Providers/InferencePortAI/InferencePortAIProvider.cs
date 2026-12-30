using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class InferencePortAIRegistration
{
    public static IServiceCollection AddInferencePortAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, InferencePortAIProvider.Id, "https://api.inferenceport.ai/v1/");
        PublicMediaDelivery.AddClient(services, InferencePortAIProvider.Assets);
        return services.AddProvider<InferencePortAIProvider>(InferencePortAIProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class InferencePortAIProvider(IHttpClientFactory clients, IProviderCredentials credentials, TimeProvider? clock = null)
    : CompatibleNativeGatewayText(clients, credentials, Id, transcriptUsageCost: ResponseCost, transcriptCost: AudioCost,
        transcriptFields: FileOnly), IDecisionsProvider, IImageModelRoutingProvider
{
    internal const string Id = "inferenceportai", Assets = "inferenceportai-assets";
    internal const string Charge = "X-Payg-Credits-Charged";
    private readonly DecisionsEndpoint decisions = new(clients, credentials);
    // Authenticated catalogs include private deployments. Share only within this provider scope.
    private Task<JsonElement>? catalog;

    protected override bool HasPublicCatalog => true;
    protected override void PrepareCompatibleRequest(ChatCompletionOptions request) { }
    protected override Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
        => catalog ??= FetchAsync(key, ct);

    private async Task<JsonElement> FetchAsync(string key, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(8));
        using var client = CreateClient();
        return await NativeHttp.GetAsync<JsonElement>(client, "models", string.IsNullOrWhiteSpace(key) ? _ => { } : Bearer(key), limit.Token);
    }

    protected override int? ReadMaxTokens(JsonElement model) => ProviderModelJson.ReadInt32(model, "max_output_length") ?? base.ReadMaxTokens(model);
    protected override bool IsModelAvailable(JsonElement model) => base.IsModelAvailable(model) && Property(model, "is_ready").ValueKind != JsonValueKind.False;
    private static bool Has(JsonElement row, string field, string value)
        => Array(Property(row, field)).Any(item => item.ValueKind == JsonValueKind.String && item.GetString() == value);

    protected override IEnumerable<string?> ReadModelTypes(JsonElement row)
    {
        switch (String(row, "type"))
        {
            case "decision" or "embedding" or "video" or "image" or "speech" or "transcription":
                yield return String(row, "type");
                break;
            case "audio":
                if (Has(row, "capabilities", "tts") || Has(row, "capabilities", "music_sfx")) yield return "speech";
                if (Has(row, "capabilities", "transcribe")) yield return "transcription";
                break;
            case "text" or "language": yield return "language"; break;
            case null:
                if (Has(row, "output_modalities", "text")) yield return "language";
                if (Has(row, "output_modalities", "image")) yield return "image";
                break;
        }
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var seen = new HashSet<(string, string?)>();
        await foreach (var model in base.ListModelsAsync(ct))
            if (seen.Add((model.Id, model.Type))) yield return model;
    }

    internal async Task<string?> ResolveTypeAsync(string model, CancellationToken ct)
    {
        try
        {
            string? type = null;
            await foreach (var entry in ListModelsAsync(ct))
                if (entry.Id == model)
                {
                    if (entry.Type == "language") return "language";
                    type ??= entry.Type;
                }
            return type;
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or JsonException or OperationCanceledException)
        {
            return null; // A catalog outage must not disable explicit chat IDs or workspace aliases.
        }
    }

    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct) => await ResolveTypeAsync(model, ct) == "image";

    internal static decimal? ResponseCost(JsonElement body) => ReportedProviderCost.Amount(Property(Property(body, "usage"), "payg_credits_charged"));
    internal static decimal? ReadCharge(string? text) => decimal.TryParse(text, NumberStyles.AllowDecimalPoint,
        CultureInfo.InvariantCulture, out var value) && value >= 0 ? value : null;

    private static bool IsBillingHeader(string name, string? value) => name.ToLowerInvariant() switch
    {
        "x-payg-credits-charged" or "x-payg-units" => ReadCharge(value) is not null,
        "x-payg-unit-label" => value is "seconds" or "tokens" or "input_chars",
        _ => false
    };

    internal static Dictionary<string, string> BillingHeaders(HttpResponseMessage response)
        => response.Headers.Where(h => IsBillingHeader(h.Key, h.Value.FirstOrDefault()))
            .ToDictionary(h => h.Key, h => h.Value.First(), StringComparer.OrdinalIgnoreCase);

    protected override Dictionary<string, string?> EmbeddingResponseHeaders(Dictionary<string, string?> headers)
    {
        var safe = base.EmbeddingResponseHeaders(headers);
        foreach (var (name, value) in headers)
            if (IsBillingHeader(name, value)) safe[name] = value;
        return safe;
    }

    // P2G sends its final usage event outside the usual Chat Completions usage envelope.
    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        using var message = NativeHttp.Post(ChatEndpointPath, ChatPayload(request, true), ChatAuth(), headers, Json, "text/event-stream");
        using var response = await NativeHttp.SendAsync(client, message, ct);
        ChatCompletionUpdate? last = null;
        ChatCompletionUsage? usage = null;
        var done = false;
        await foreach (var (name, data) in NativeHttp.ReadNamedSseAsync(response, ct))
        {
            if (data == "[DONE]") { done = true; continue; }
            var part = JsonSerializer.Deserialize<ChatCompletionUpdate>(data, Json) ?? throw new JsonException("Missing InferencePort event.");
            if (name == "payg-usage" || part.Usage is null && part.AdditionalProperties?.ContainsKey("payg_credits_charged") == true)
            {
                var fields = ToObject(usage ?? new ChatCompletionUsage());
                foreach (var (key, value) in part.AdditionalProperties ?? []) fields[key] = Copy(value);
                foreach (var (native, standard) in new[] { ("payg_input_tokens", "prompt_tokens"), ("payg_output_tokens", "completion_tokens"), ("payg_total_tokens", "total_tokens") })
                    if (fields[native] is { } count) fields[standard] = count.DeepClone();
                yield return new() { Id = last?.Id ?? part.Id, Model = last?.Model ?? request.Model, Created = last?.Created ?? part.Created,
                    Usage = fields.Deserialize<ChatCompletionUsage>(Json) };
                yield break;
            }
            if (done) throw new JsonException("Unexpected chat content after completion.");
            last = part;
            usage = part.Usage ?? usage;
            yield return part;
            if (part.AdditionalProperties?.ContainsKey("error") == true) yield break;
        }
        if (!done) throw new IOException("The upstream did not send a terminal event.");
    }

    public Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => decisions.DecideAsync(request, headers, ct);
    public Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => decisions.DecideAsync(request, headers, ct);

    private sealed class DecisionsEndpoint(IHttpClientFactory factory, IProviderCredentials keys) : CompatibleSystemOne(factory, keys, Id)
    {
        protected override int ChoiceLimit(string model) => 64;
        protected override int MaximumScoreLevels => 64;
        protected override bool AdditionalResponseHeader(string name) => name.Equals(Charge, StringComparison.OrdinalIgnoreCase) || base.AdditionalResponseHeader(name);
        protected override decimal? HeaderCost(Dictionary<string, string?> headers) => ReadCharge(headers.GetValueOrDefault(Charge));
        protected override Task<decimal?> DecisionCostAsync(HttpClient client, string model, JsonElement usage, CancellationToken ct)
            => Task.FromResult(ReportedProviderCost.Amount(Property(usage, "payg_credits_charged")));

        protected override JsonElement BuildPayload(string model, JsonElement state, JsonElement images, JsonElement textState, Dictionary<string, object> questions)
        {
            if (state.ValueKind is not (JsonValueKind.String or JsonValueKind.Object or JsonValueKind.Array)
                || state.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(state.GetString()))
                throw new ProviderRequestException("System One requires nonempty text or JSON state.");
            if (JsonSerializer.SerializeToUtf8Bytes(new { state, questions }, WireJson).Length > 1024 * 1024)
                throw new ProviderRequestException("System One state and questions exceed 1 MiB.", 413);
            return base.BuildPayload(model, state, images, textState, questions);
        }

        // The compatibility contract has no per-question error variant. Retain the native error in provider metadata.
        protected override DecisionAnswer ReadAnswer(DecisionQuestion question, JsonElement answer)
            => Property(answer, "error").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
                ? new DecisionRefusalAnswer() : base.ReadAnswer(question, answer);
    }
}
