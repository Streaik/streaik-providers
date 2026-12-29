using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class EldrimRegistration
{
    public static IServiceCollection AddEldrim(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, EldrimProvider.Id, "https://api.eldrim.net/v1/");
        InferenceResponseHeaders.Register(services, EldrimProvider.Id, "X-Request-Id", "X-Eldrim-Policy", "X-Eldrim-Provider",
            "X-Eldrim-Residency", "X-Eldrim-AI-Generated");
        services.AddScoped(sp => new EldrimCompletions(sp.GetRequiredService<EldrimProvider>(),
            sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<IProviderCredentials>()));
        return services.AddProvider<EldrimProvider>(EldrimProvider.Id, "anthropic-version");
    }
}

internal sealed class EldrimProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IResponsesProvider, IMessagesProvider, IDecisionsProvider
{
    internal const string Id = "eldrim";
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, providerOptionsEnvelope: true, errorCode: Code);
    private readonly Func<Entry, Decisions> createDecisions = entry => new(clients, credentials, entry);
    private JsonElement? catalog;

    internal sealed record Entry(string Model, HashSet<string> Endpoints, ModelPricing? Rates)
    {
        internal bool Has(string path) => Endpoints.Contains("/v1/" + path);
    }

    // The provider is scoped. Do not share account prices, residency or campaign eligibility across requests.
    private async Task<JsonElement> CatalogAsync(CancellationToken ct) => catalog ??= await FetchModelsAsync(ApiKey(), ct);

    private static Entry Read(JsonElement row)
    {
        var endpoints = Array(Property(row, "endpoints")).Where(e => e.ValueKind == JsonValueKind.String)
            .Select(e => e.GetString()!).ToHashSet(StringComparer.Ordinal);
        if (Property(row, "endpoints").ValueKind != JsonValueKind.Array && String(row, "endpoint") is { } primary)
            endpoints.Add(primary);
        var price = Property(row, "pricing");
        ModelPricing? rates = null;
        if (String(price, "source") == "campaign") rates = new();
        else if (String(price, "currency") == "USD" && Micro(price, "input") is { } input && Micro(price, "output") is { } output)
            rates = new() { Input = input, Output = output };
        return new(String(row, "id")!, endpoints, rates);

        static decimal? Micro(JsonElement price, string side) => Property(price, side + "_micro_usd_per_million_tokens") is
            { ValueKind: JsonValueKind.Number } amount && amount.TryGetInt64(out var n) && n >= 0 ? n / 1_000_000_000_000m : null;
    }

    internal async Task<Entry> ResolveAsync(string model, CancellationToken ct)
    {
        foreach (var row in Array(Property(await CatalogAsync(ct), "data")))
            if (String(row, "id") is { Length: > 0 } id && (model == id || Array(Property(row, "aliases")).Any(a => a.ValueKind == JsonValueKind.String && a.GetString() == model)))
                return Read(row);
        throw new ProviderRequestException("Model unavailable for this Eldrim account.", 404);
    }

    internal async Task<Entry> RequireAsync(string? model, string path, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(model)) throw new ProviderRequestException("An Eldrim model is required.");
        var entry = await ResolveAsync(model, ct);
        if (!entry.Has(path)) throw new ProviderRequestException($"Eldrim model does not support /v1/{path}.", 400);
        return entry;
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        foreach (var row in Array(Property(await CatalogAsync(ct), "data")))
        {
            if (String(row, "id") is not { Length: > 0 } model) continue;
            var entry = Read(row);
            if (entry.Has("chat/completions") || entry.Has("responses") || entry.Has("messages")) yield return Describe("language");
            if (entry.Has("embeddings")) yield return Describe("embedding");
            if (entry.Has("systemone")) yield return Describe("decision");

            Model Describe(string type) => new() { Id = model, Name = model, OwnedBy = Id, Type = type,
                Created = ProviderModelJson.ReadCreated(row), Pricing = entry.Rates,
                ContextWindow = Property(row, "context_tokens") is { ValueKind: JsonValueKind.Number } size && size.TryGetInt32(out var n) ? n : null,
                Description = string.Join(", ", entry.Endpoints) };
        }
    }

    internal static string? Code(JsonElement body) => String(Property(body, "error"), "code");
    protected override Func<JsonElement, string?> NativeErrorCode => Code;

    protected override async Task<string> RouteChatAsync(ChatCompletionOptions request, Dictionary<string, JsonElement> payload, CancellationToken ct)
    {
        await RequireAsync(request.Model, "chat/completions", ct);
        return "chat/completions";
    }

    protected override async Task<(JsonElement Body, Dictionary<string, string?> Headers)> SendEmbeddingAsync(HttpClient client,
        Dictionary<string, JsonElement> body, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await RequireAsync(body["model"].GetString()!, "embeddings", ct);
        return await base.SendEmbeddingAsync(client, body, headers, ct);
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await RequireAsync(request.Model, "responses", ct);
        return await text.CreateResponseAsync(request, headers, ct);
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await RequireAsync(request.Model, "responses", ct);
        await foreach (var part in text.StreamResponseAsync(request, headers, ct)) yield return part;
    }

    public async Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await RequireAsync(request.Model, "messages", ct);
        return await text.CreateMessageAsync(request, headers, ct);
    }

    public async IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await RequireAsync(request.Model, "messages", ct);
        await foreach (var part in text.StreamMessageAsync(request, headers, ct)) yield return part;
    }

    public async Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var decisions = createDecisions(await RequireAsync(request.Model, "systemone", ct));
        return await decisions.DecideAsync(request, headers, ct);
    }

    public async Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var decisions = createDecisions(await RequireAsync(request.Model, "systemone", ct));
        return await decisions.DecideAsync(request, headers, ct);
    }

    private sealed class Decisions(IHttpClientFactory factory, IProviderCredentials keys, Entry entry) : SystemOneDecisionProvider(factory, keys, Id)
    {
        protected override bool DirectResult => true;
        protected override string DecisionPath => "systemone";
        protected override int QuestionLimit => 32;
        protected override bool UsesTextNoulCriteria(string model) => true;
        protected override Task ValidateModelAsync(string model, CancellationToken ct) => Task.CompletedTask;
        protected override JsonElement BuildPayload(string model, JsonElement state, JsonElement images, JsonElement textState, Dictionary<string, object> questions)
        {
            if (state.ValueKind != JsonValueKind.String) throw new ProviderRequestException("Eldrim decisions require text state.");
            var payload = JsonSerializer.SerializeToElement(new { model, state, questions }, Json);
            if (Encoding.UTF8.GetByteCount(payload.GetRawText()) > 128 * 1024) throw new ProviderRequestException("Eldrim decision exceeds 128 KiB.", 413);
            return payload;
        }

        protected override Task<decimal?> DecisionCostAsync(HttpClient client, string model, JsonElement usage, CancellationToken ct)
            => Task.FromResult<decimal?>(entry.Rates is { } rates && entry.Model == model && Property(usage, "input_tokens") is { ValueKind: JsonValueKind.Number } input
                && Property(usage, "output_tokens") is { ValueKind: JsonValueKind.Number } output
                && input.TryGetInt32(out var i) && output.TryGetInt32(out var o) && i >= 0 && o >= 0
                ? i * rates.Input + o * rates.Output : null);
    }
}
