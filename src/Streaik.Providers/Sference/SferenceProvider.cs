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

public static class SferenceRegistration
{
    public static IServiceCollection AddSference(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SferenceProvider.Id, "https://api.sference.com/v1/");
        return services.AddProvider<SferenceProvider>(SferenceProvider.Id, "Idempotency-Key", "anthropic-version", "anthropic-beta");
    }
}

internal sealed class SferenceProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id, errorCode: Code), INativeChatOptionsProvider,
      IResponsesProvider, IMessagesProvider, IDecisionsProvider
{
    internal const string Id = "sference";
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01",
        providerOptionsEnvelope: true, legacyMetadata: true, prepare: ValidateMode, requireTerminalEvent: true, errorCode: Code);
    internal DirectSystemOneProvider DecisionAdapter { get; } = new DecisionsEndpoint(clients, credentials);
    private static string? Code(JsonElement body) => String(Property(body, "error"), "code");

    protected override bool HasPublicCatalog => true;
    protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.GetAsync<JsonElement>(client, "models", string.IsNullOrWhiteSpace(key) ? _ => { } : Bearer(key), ct);
    }

    protected override IEnumerable<string?> ReadModelTypes(JsonElement model) => String(model, "modality") switch
    {
        "text_generation" => ["language"],
        "decisions" => ["decision"],
        _ => []
    };

    protected override int? ReadContextWindow(JsonElement model) => ProviderModelJson.ReadInt32(model, "context_tokens");

    protected override string? ReadModelDescription(JsonElement model)
    {
        var capabilities = Property(model, "capabilities");
        var details = new List<string>();
        if (String(model, "alias_of") is { Length: > 0 } target) details.Add($"Alias of {target}");
        foreach (var (field, label) in new[] { ("image_input", "Image input"), ("pdf_input", "PDF input"), ("tools", "Tools"), ("thinking", "Thinking") })
            if (Property(Property(capabilities, field), "supported").ValueKind == JsonValueKind.True) details.Add(label);
        return details.Count > 0 ? string.Join(", ", details) : base.ReadModelDescription(model);
    }

    protected override ModelPricing? Pricing(JsonElement model)
    {
        var rates = Property(model, "pricing");
        decimal? Rate(string field) => ProviderPrices.TokenPrice(Property(rates, field)) is >= 0 and var price ? price / 1_000_000m : null;
        var output = String(model, "modality") == "decisions" ? 0m : Rate("output_per_million_usd");
        return Rate("input_per_million_usd") is { } input && output.HasValue
            ? new() { Input = input, Output = output.Value, InputCacheRead = Rate("cached_input_per_million_usd") } : null;
    }

    private static void ValidateMode(string path, Dictionary<string, JsonElement> body)
    {
        if (body.GetValueOrDefault("background").ValueKind == JsonValueKind.True
            || NativeMediaOptions.StringOption(body, "service_tier") == "batch"
            || path == "responses" && Property(body.GetValueOrDefault("metadata"), "completion_window").ValueKind == JsonValueKind.String)
            throw new ProviderRequestException("Sference background and batch execution are not supported.");
    }

    protected override object BuildCompatiblePayload(ChatCompletionOptions request, bool stream)
    {
        var body = NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);
        ValidateMode("chat/completions", body);
        if (stream) NativeOptionsPayload.IncludeUsage(body);
        return body;
    }

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateMessageAsync(request, headers, ct);
    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamMessageAsync(request, headers, ct);
    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(request, headers, ct);
    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamResponseAsync(request, headers, ct);
    public Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => DecisionAdapter.DecideAsync(request, headers, ct);
    public Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => DecisionAdapter.DecideAsync(request, headers, ct);

    private sealed class DecisionsEndpoint(IHttpClientFactory clients, IProviderCredentials credentials)
        : DirectSystemOneProvider(clients, credentials, Id)
    {
        protected override string DecisionPath => "decisions";
        protected override int QuestionLimit => 64;
        protected override bool RequiresInstructions => false;
        protected override bool SupportsImages => true;
        protected override int MinimumChoices => 1;
        protected override int ChoiceLimit(string model) => 256;
        protected override int MinimumScoreLevels => 1;
        protected override int MaximumScoreLevels => 256;
        protected override bool ValidQuestionId(string value) => !string.IsNullOrWhiteSpace(value);
        protected override bool AcceptsOption(JsonProperty option) => option.Name == "assets" && option.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Null;
        protected override Task ValidateModelAsync(string model, CancellationToken ct) => model.Length is > 0 and <= 128
            ? Task.CompletedTask : throw new ProviderRequestException("Expected a Sference model ID of 1–128 characters.");

        protected override JsonElement BuildPayload(DecisionRequest request, JsonElement state, JsonElement images, JsonElement textState,
            Dictionary<string, object> questions)
        {
            var body = new Dictionary<string, object> { ["model"] = request.Model, ["state"] = state, ["questions"] = questions };
            if (images.ValueKind == JsonValueKind.Array)
            {
                SystemOne.SystemOneProvider.ValidateImages(images);
                body["images"] = images;
            }
            foreach (var option in DecisionRequests.Options(request, Id))
            {
                if (option.Name != "assets" || option.Value.ValueKind == JsonValueKind.Null) continue;
                if (body.ContainsKey("images") || option.Value.EnumerateObject().Count() > 4
                    || option.Value.EnumerateObject().Any(asset => Property(asset.Value, "part").ValueKind != JsonValueKind.Undefined))
                    throw new ProviderRequestException("Use images or up to four inline Sference assets, not both.");
                body["assets"] = option.Value;
            }
            var payload = JsonSerializer.SerializeToElement(body, WireJson);
            if (Encoding.UTF8.GetByteCount(payload.GetRawText()) > 13 * 1024 * 1024)
                throw new ProviderRequestException("Sference Decisions requests cannot exceed 13 MiB.", 413);
            return payload;
        }
    }
}
