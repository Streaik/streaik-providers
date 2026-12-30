using System.Globalization;
using System.Runtime.CompilerServices;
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

public static class FluenceRegistration
{
    public static IServiceCollection AddFluence(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, FluenceProvider.Id, (_, client) =>
        {
            client.BaseAddress = new("https://api.fluence.cloud/v1/");
            client.Timeout = TimeSpan.FromMinutes(10);
        });
        ProviderServiceCollectionExtensions.AddClient(services, "fluence-delivery", "https://api.fluence.cloud/");
        return services.AddProvider<FluenceProvider>(FluenceProvider.Id, "Idempotency-Key", "X-Fluence-Max-Cost-Usd",
            "X-Fluence-Price-Limit", "X-Fluence-Allow-Refusal-Fees", "X-Fluence-Web-Search", "X-Fluence-Redaction",
            "X-Fluence-Protection", "X-Fluence-Protection-Mode", "X-Fluence-Prompt-Cache", "X-Fluence-Prompt-Cache-Session");
    }
}

internal sealed partial class FluenceProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleGatewayAudio(clients, credentials, Id, transcriptFields: TranscriptFields, transcriptCost: HeaderCost),
      IResponsesProvider, IMessagesProvider, IDecisionsProvider, IImageModelRoutingProvider, IStreamingSpeechProvider, IVideoProvider
{
    internal const string Id = "fluence";
    private const string Charge = "X-Fluence-Charged-Usd";
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01",
        messagesApiKeyOnly: true, fixedAnthropicVersion: true, providerOptionsEnvelope: true, legacyMetadata: true, observe: Observe);
    internal DirectSystemOneProvider DecisionAdapter { get; } = new Jev(clients, credentials);
    private sealed record Entry(Model Model, string[] Protocols, string? Voice = null, string? Parent = null);
    private Task<List<Entry>>? listing;
    private Task<List<Entry>> Catalog(CancellationToken ct) => listing ??= DiscoverAsync(ct);

    private async Task<List<Entry>> DiscoverAsync(CancellationToken ct)
    {
        var key = ConfiguredApiKey();
        if (string.IsNullOrWhiteSpace(key)) return [];
        using var client = CreateClient();
        var body = await NativeHttp.GetAsync<JsonElement>(client, "models?output_modalities=all", NativeHttp.Bearer(key), ct);
        var entries = new List<Entry>();
        var seen = new HashSet<(string, string)>();
        foreach (var item in Array(Property(body, "data")))
        {
            var row = NativeMediaOptions.SafeResult(item, key);
            if (String(row, "id") is not { Length: > 0 } model) continue;
            var protocols = Array(Property(row, "protocols")).Select(x => x.ToString()).ToArray();
            var types = Array(Property(row, "output_modalities")).Concat(Array(Property(row, "endpoints")))
                .Select(x => x.ToString()).Concat(protocols).Select(x => x switch
                {
                    "chat/completions" or "responses" or "messages" or "text" => "language",
                    "embeddings" => "embedding", "images/generations" or "images/edits" or "image" => "image",
                    "speech" or "audio/speech" => "speech", "transcription" or "audio/transcriptions" => "transcription",
                    "music" or "audio/music" => "music", "video" or "videos" => "video", _ => null
                }).OfType<string>().Distinct().ToList();
            if (model is "typesafe/jev" or "jev") types = ["decision"];
            if (IsExtraction(model)) types = ["extraction"];
            foreach (var type in types)
            {
                if (!seen.Add((model, type))) continue;
                entries.Add(new(new Model { Id = model, Name = String(row, "name") ?? model, Type = type,
                    OwnedBy = String(row, "owned_by") ?? Id, Description = String(row, "description"),
                    MaxTokens = ProviderModelJson.ReadInt32(row, "max_output_tokens"), ContextWindow = ProviderModelJson.ReadInt32(row, "context_length"),
                    Tags = type == "video" ? ["video"] : null }, protocols));
                if (type != "speech") continue;
                foreach (var voice in Array(Property(row, "voices")))
                {
                    var name = voice.ValueKind == JsonValueKind.String ? voice.GetString() : String(voice, "id");
                    if (string.IsNullOrWhiteSpace(name) || name.Contains('/') || name.Any(char.IsControl) || !seen.Add(($"{model}/{name}", type))) continue;
                    entries.Add(new(new Model { Id = $"{model}/{name}", Type = type, Name = $"{model} · {name}", OwnedBy = Id, Tags = ["voice"] }, protocols, name, model));
                }
            }
        }
        return entries;
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var entry in await Catalog(ct)) yield return entry.Model;
    }

    internal async Task<string?> ResolveModelTypeAsync(string model, CancellationToken ct)
        => (await Catalog(ct)).FirstOrDefault(e => e.Model.Id == model)?.Model.Type;
    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct)
        => (await Catalog(ct)).Any(e => e.Model.Id == model && e.Model.Type == "image");
    internal async Task<(bool Chat, bool Messages)> DialectAsync(string model, CancellationToken ct)
    {
        var protocols = (await Catalog(ct)).FirstOrDefault(e => e.Model.Id == model && e.Model.Type == "language")?.Protocols;
        if (protocols is null) throw new ProviderRequestException("Select a listed Fluence language model.", 422);
        if (protocols.Contains("chat/completions")) return (true, false);
        if (protocols.Contains("responses")) return (false, false);
        if (protocols.Contains("messages")) return (false, true);
        throw new ProviderRequestException("No supported Fluence language protocol.", 422);
    }

    protected override void PrepareCompatibleRequest(ChatCompletionOptions request) { }
    protected override Action<object, HttpResponseMessage> ObserveTextResponse => Observe;
    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(request, headers, ct);
    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamResponseAsync(request, headers, ct);
    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateMessageAsync(request, headers, ct);
    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamMessageAsync(request, headers, ct);
    public Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => DecisionAdapter.DecideAsync(request, headers, ct);
    public Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => DecisionAdapter.DecideAsync(request, headers, ct);

    private sealed class Jev(IHttpClientFactory clients, IProviderCredentials credentials) : CompatibleSystemOne(clients, credentials, Id)
    {
        protected override Task ValidateModelAsync(string model, CancellationToken ct) => model is "typesafe/jev" or "jev"
            ? Task.CompletedTask : throw new ProviderRequestException("Select the Fluence Jev decision model.");
        protected override Task<(JsonElement Body, Dictionary<string, string?> Headers)> PostDecisionAsync(HttpClient client,
            JsonElement payload, string key, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        {
            if (System.Text.Encoding.UTF8.GetByteCount(payload.GetRawText()) > 30000) throw new ProviderRequestException("Jev accepts up to 30,000 UTF-8 bytes.");
            return base.PostDecisionAsync(client, payload, key, headers, ct);
        }
        protected override bool AdditionalResponseHeader(string name) => base.AdditionalResponseHeader(name) || name.Equals(Charge, StringComparison.OrdinalIgnoreCase);
        protected override decimal? ResponseCost(JsonElement body, Dictionary<string, string?> headers) => Cost(body, headers);
    }

    private static decimal? Parse(string? value) => decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n) && n >= 0 ? n : null;
    internal static decimal? HeaderCost(HttpResponseMessage response) => response.Headers.TryGetValues(Charge, out var values) ? Parse(values.FirstOrDefault()) : null;
    internal static decimal? Cost(JsonElement body, IReadOnlyDictionary<string, string?> headers)
        => Verified(Property(body, Id), Property(body, "usage"), Parse(headers.GetValueOrDefault(Charge)), String(body, "charge_basis"));

    private static decimal? Verified(JsonElement native, JsonElement usage, decimal? header, string? basis = null)
    {
        var bill = Property(native, "billing");
        var supplier = Property(bill, "supplier_bill");
        if (basis == "estimated" || String(native, "charge_basis") == "estimated" || String(bill, "charge_basis") == "estimated"
            || String(bill, "status") is not (null or "settled") || String(bill, "currency") is not (null or "USD")
            || String(bill, "supplier_bill") == "pending" || String(supplier, "status") is "pending" or "fallback"
            || Property(supplier, "provisional").ValueKind == JsonValueKind.True || Property(bill, "provisional").ValueKind == JsonValueKind.True) return null;
        return ReportedProviderCost.Amount(Property(bill, "charged_usd")) ?? header
            ?? ReportedProviderCost.Amount(Property(Property(native, "usage"), "cost")) ?? ReportedProviderCost.Amount(Property(usage, "cost"));
    }

    private static void Observe(object value, HttpResponseMessage response)
    {
        decimal? Amount(Dictionary<string, JsonElement>? fields, object? usage) => Verified(fields?.GetValueOrDefault(Id) ?? default,
            usage is null ? default : JsonSerializer.SerializeToElement(usage, Json), HeaderCost(response), fields?.GetValueOrDefault("charge_basis").ToString());
        void Attach(ResponseResult result)
        {
            if (Amount(result.AdditionalProperties, result.Usage) is { } amount)
                (result.Metadata ??= new())["gateway"] = ReportedProviderCost.Gateway(default, amount);
        }
        switch (value)
        {
            case ChatCompletion chat: chat.MetadataExtensions = ReportedProviderCost.Attach(chat.MetadataExtensions, Amount(chat.AdditionalProperties, chat.Usage)); break;
            case ChatCompletionUpdate chunk: chunk.AdditionalProperties = ReportedProviderCost.Chat(chunk.AdditionalProperties, Amount(chunk.AdditionalProperties, chunk.Usage)); break;
            case ResponseResult result: Attach(result); break;
            case ResponseCompleted { Response: { } result }: Attach(result); break;
            case ResponseIncompleteEvent { Response: { } result }: Attach(result); break;
            case ResponseFailed { Response: { } result }: Attach(result); break;
            case MessagesResponse message: message.Metadata = ReportedProviderCost.Attach(message.Metadata, Amount(message.AdditionalProperties, message.Usage)); break;
            case MessageStreamPart { Type: "message_delta" } part: part.Metadata = ReportedProviderCost.Attach(part.Metadata, Amount(part.AdditionalProperties, part.Usage)); break;
        }
    }

    protected override Dictionary<string, string?> EmbeddingResponseHeaders(Dictionary<string, string?> headers)
    {
        var safe = base.EmbeddingResponseHeaders(headers);
        if (headers.TryGetValue(Charge, out var value)) safe[Charge] = value;
        return safe;
    }

    internal static bool IsExtraction(string model) => model is "cloudflare/clairic" or "xerj/xerj-reader-1";
    internal async Task<ExtractionResponse> ExtractAsync(string model, ExtractionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.State is not [DecisionTextPart part] || request.Fields.Count < 1 || request.Fields.Count > (model == "cloudflare/clairic" ? 64 : 20))
            throw new ProviderRequestException("Fluence extraction requires a text state and a supported number of fields.");
        using var client = CreateClient();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "systemone", new { model, state = part.Text, fields = request.Fields },
            NativeHttp.Bearer(ApiKey()), headers, Json, ct);
        var body = NativeMediaOptions.SafeResult(raw, ApiKey());
        var answers = new Dictionary<string, ExtractionAnswer>();
        foreach (var (name, field) in request.Fields)
        {
            var answer = Property(Property(body, "answers"), name);
            var value = answer.ValueKind == JsonValueKind.Object ? Property(answer, "value") : answer;
            if (value.ValueKind == JsonValueKind.Undefined) throw new JsonException("Missing Fluence extraction answer.");
            var typed = new Dictionary<string, object> { ["type"] = field.Type, ["value"] = value };
            if (Property(answer, "confidence") is { ValueKind: JsonValueKind.Number } confidence) typed["confidence"] = confidence;
            answers[name] = JsonSerializer.SerializeToElement(typed, Json).Deserialize<ExtractionAnswer>(Json) ?? throw new JsonException();
        }
        return new() { Answers = answers, Warnings = [], ProviderMetadata = ReportedProviderCost.Attach(NativeMediaOptions.Metadata(Id, body), Cost(body, upstream)),
            Response = new() { Body = body, ModelId = request.Model, Timestamp = DateTimeOffset.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(upstream) } };
    }
}
