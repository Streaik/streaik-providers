using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.BroadRouter;

public static class BroadRouterRegistration
{
    public static IServiceCollection AddBroadRouter(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, BroadRouterProvider.Id, "https://inference.broadnet.ai/v1/");
        services.AddMemoryCache();
        services.AddHttpContextAccessor();
        services.AddHttpClient(BroadRouterProvider.Id).AddHttpMessageHandler(sp =>
            new BroadNetRequestIdHandler(sp.GetRequiredService<IHttpContextAccessor>()));
        return services.AddProvider<BroadRouterProvider>(BroadRouterProvider.Id);
    }

    private sealed class BroadNetRequestIdHandler(IHttpContextAccessor accessor) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct);
            if (request.Method == HttpMethod.Post && accessor.HttpContext?.Response is { HasStarted: false } downstream
                && response.Headers.TryGetValues("X-Request-ID", out var values)
                && values.FirstOrDefault() is { Length: > 0 and <= 256 } id
                && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
                && (request.Headers.Authorization?.Parameter is not { Length: > 0 } key || !id.Contains(key, StringComparison.Ordinal)))
                downstream.Headers["X-Request-ID"] = id;
            return response;
        }
    }
}

internal sealed class BroadRouterProvider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IChatAudioRoutingProvider,
      ITranscriptionProvider, IRawAudioTranscriptionProvider, IDecisionsProvider
{
    internal const string Id = "broadrouter";
    private const string Arabic = "broadnet/cohere-transcribe-arabic";
    private const string Multilingual = "broadnet/cohere-transcribe";
    private const string Translate = "broadnet/translate";
    private const string Decider = "broadnet/decider-1";
    private const string Latest = "broadnet/decider-latest";
    private const int FileLimit = 26_214_400;

    private readonly CompatibleTranscriptionEndpoints transcription = new(clients, credentials, Id, "audio/transcriptions",
        includeResponseMetadata: true, batchResponseFormat: null, sanitizeResponseMetadata: true, prepareFields: PrepareTranscription);

    public bool IsSpeechModel(string model) => false;
    public bool IsTranscriptionModel(string model) => model is Arabic or Multilingual;
    protected override bool AcceptChatOptionEnvelopes => true;

    protected override object BuildCompatiblePayload(ChatCompletionOptions request, bool stream)
    {
        var payload = (Dictionary<string, JsonElement>)base.BuildCompatiblePayload(request, stream);
        if (stream) payload.TryAdd("stream_options", JsonSerializer.SerializeToElement(new StreamOptions { IncludeUsage = true }, Json));
        return payload;
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        using var client = CreateClient();
        var catalog = await NativeHttp.GetAsync<JsonElement>(client, "models", ChatAuth(), ct);
        var prices = await PricesAsync(client, ct);
        var cards = Array(Property(prices, "models")).Where(row => String(row, "id") is not null)
            .ToLookup(row => String(row, "id"), StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var entries = catalog.ValueKind == JsonValueKind.Array ? catalog : Property(catalog, "data");
        foreach (var item in Array(entries))
        {
            if (String(item, "id") is not { Length: > 0 } id || Property(item, "active").ValueKind == JsonValueKind.False) continue;
            var price = cards[id].FirstOrDefault();
            if (String(price, "status") == "on_request" || !seen.Add(id)) continue;
            var type = id is Decider or Latest ? "decision" : IsTranscriptionModel(id) ? "transcription"
                : String(price, "kind") == "stt" ? "transcription" : "language";
            ModelPricing? pricing = null;
            if (id != Translate && type == "language" && ProviderPrices.ReadPair(price, "input_per_m", "output_per_m") is { } rates)
            {
                rates.Input /= 1_000_000;
                rates.Output /= 1_000_000;
                rates.InputCacheRead = ProviderPrices.TokenPrice(Property(price, "cached_input_per_m")) / 1_000_000;
                pricing = rates;
            }
            yield return new()
            {
                Id = id, Name = String(item, "display_name") ?? String(item, "name") ?? String(price, "name") ?? id,
                Type = type, OwnedBy = Id, Description = String(item, "description"), Created = ProviderModelJson.ReadCreated(item),
                Tags = id == Translate ? ["translate"] : null, ContextWindow = ReadContextWindow(item) ?? ReadContextWindow(price),
                MaxTokens = ReadMaxTokens(item), Pricing = pricing
            };
        }
        // The documented alias may be omitted from the public index.
        if (seen.Contains(Decider) && !seen.Contains(Latest))
            yield return new() { Id = Latest, Name = "BroadNet Decider (latest)", Type = "decision", OwnedBy = Id };
    }

    private async Task<JsonElement> PricesAsync(HttpClient client, CancellationToken ct)
    {
        var key = (Id, "pricing.json");
        if (cache.TryGetValue(key, out JsonElement cached)) return cached;
        try
        {
            var prices = await NativeHttp.GetAsync<JsonElement>(client, "/pricing.json", _ => { }, ct);
            return cache.Set(key, prices, TimeSpan.FromHours(1));
        }
        catch (Exception error) when (!ct.IsCancellationRequested && error is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            return default; // Public pricing is optional; the configured model list is authoritative.
        }
    }

    public override Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        ValidateChatModel(request.Model);
        if (request.Model == Translate) request.StreamOptions = null;
        return base.CompleteChatAsync(request, headers, ct);
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        ValidateChatModel(request.Model);
        if (request.Model == Translate)
        {
            // Framing a completed translation is not upstream streaming.
            yield return NativeTextTask.Completed(await CompleteChatAsync(request, headers, ct));
            yield break;
        }

        await foreach (var chunk in base.StreamChatAsync(request, headers, ct)) yield return chunk;
    }

    private void ValidateChatModel(string model)
    {
        if (IsTranscriptionModel(model) || model is Decider or Latest)
            throw new ProviderRequestException("This BroadNet model does not support chat completions.", 422);
    }

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var file = request.Files.GetFile("file");
        if (file is null || request.Files.Count != 1) throw new ProviderRequestException("Expected one audio file named 'file'.");
        ValidateFile(file.Length, file.ContentType);
        if (request["stream"].Count > 0 && request["stream"] != "false")
            throw new ProviderRequestException("BroadNet transcription is batch only.", 422);
        var fields = request.ToDictionary(field => field.Key, field => field.Value, StringComparer.OrdinalIgnoreCase);
        if (model == Arabic && string.IsNullOrWhiteSpace(fields.GetValueOrDefault("language").ToString())) fields["language"] = "ar";
        return transcription.NativeAsync(model, new FormCollection(fields, request.Files), headers, ct);
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (mime, _) = HttpFileTranscription.FileType(mediaType);
        ValidateFile(audio.CanSeek ? audio.Length - audio.Position : null, mime);
        using var buffered = audio.CanSeek ? null : new MemoryStream();
        if (buffered is not null)
        {
            var block = new byte[81920];
            int count;
            while ((count = await audio.ReadAsync(block, ct)) > 0)
            {
                ValidateFile(buffered.Length + count, mime);
                await buffered.WriteAsync(block.AsMemory(0, count), ct);
            }
            ValidateFile(buffered.Length, mime);
            buffered.Position = 0;
        }
        var fields = NativeMediaOptions.Read(Id, options, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "model", "file" });
        if (fields.Remove("stream", out var stream) && stream.ValueKind != JsonValueKind.False)
            throw new ProviderRequestException("BroadNet transcription is batch only.", 422);
        if (model == Arabic && string.IsNullOrWhiteSpace(language) && !fields.ContainsKey("language")) language = "ar";
        return await transcription.TranscribeAsync(model, buffered ?? audio, mime, fileName, language, fields, headers, ct);
    }

    private static void ValidateFile(long? size, string mediaType)
    {
        if (size == 0) throw new ProviderRequestException("Audio must not be empty.");
        if (size > FileLimit) throw new ProviderRequestException("BroadNet audio files cannot exceed 26,214,400 bytes.", 413);
        if (HttpFileTranscription.FileType(mediaType).Mime is not ("audio/wav" or "audio/mpeg"))
            throw new ProviderRequestException("BroadNet accepts WAV or MP3 audio.", 415);
    }

    private static void PrepareTranscription(Dictionary<string, JsonElement> fields)
    {
        if (fields.Remove("response_format", out var format) && (format.ValueKind != JsonValueKind.String || format.GetString() != "json"))
            throw new ProviderRequestException("BroadNet transcription returns JSON only.", 422);
        if (fields.Keys.Any(field => !field.Equals("language", StringComparison.OrdinalIgnoreCase)))
            throw new ProviderRequestException("BroadNet transcription accepts only model, file, and language.", 422);
        var language = fields.Values.SingleOrDefault();
        if (language.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(language.GetString()))
            throw new ProviderRequestException("A transcription language is required by BroadNet.");
        NativeMediaOptions.Set(fields, "language", language.GetString());
    }

    public async Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        return await OpenAICompatibleDecisions.DecideAsync(client, "decisions", ApiKey(), request, headers, ct, ValidateDecision);
    }

    public async Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        return await OpenAICompatibleDecisions.DecideAsync(client, "decisions", ApiKey(), Id, request, headers, ct,
            ValidateDecision, sanitizeMetadata: true);
    }

    private static void ValidateDecision(OpenAIDecisionRequest request, JsonElement? rawInput)
    {
        if (request.Model is not (Decider or Latest)) throw new ProviderRequestException("Unsupported BroadNet decision model.", 422);
        if (request.SafetyIdentifier is not null || request.PromptCacheKey is not null || request.PromptCacheOptions is not null
            || request.AdditionalProperties?.Count > 0)
            throw new ProviderRequestException("BroadNet Decisions accepts only model, input, and questions.");
        if (request.Questions.Count > 128 || request.Questions.Any(question => string.IsNullOrWhiteSpace(question.Name))
            || request.Questions.Select(question => question.Name).Distinct(StringComparer.Ordinal).Count() != request.Questions.Count)
            throw new ProviderRequestException("BroadNet Decisions requires 1–128 uniquely named questions.");
        if (request.Input.Items?.Any(item => item is OpenAIDecisionInputMessage message
                && message.Content.Parts?.Any(part => part is not OpenAIDecisionInputText) == true) == true
            || request.Questions.Any(question => question.InstructionContent?.Parts?.Any(part => part is not OpenAIDecisionInputText) == true))
            throw new ProviderRequestException("BroadNet Decisions supports text input only.", 422);
        if (request.Questions.Any(question => question is OpenAIDecisionChoiceQuestion { Choices.Count: < 2 or > 255 }
                or OpenAIDecisionScoreQuestion { Levels.Count: < 2 or > 10 }))
            throw new ProviderRequestException("BroadNet Decisions requires 2–255 choices or 2–10 score levels.");
    }
}
