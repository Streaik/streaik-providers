using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class GrundenRegistration
{
    public static IServiceCollection AddGrunden(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, GrundenProvider.Id, "https://api.grunden.ai/v1/");
        return services.AddProvider<GrundenProvider>(GrundenProvider.Id,
            "X-Grunden-Org", "X-Request-ID", "Idempotency-Key", "X-Diarize-Attestation");
    }
}

internal sealed class GrundenProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleInferenceProvider(clients, credentials, Id), IMessagesProvider
{
    internal const string Id = "grunden";
    internal const string SpeechLabel = "X-AI-Generated";
    private static readonly IReadOnlySet<string> Diarization = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "diarize", "min_speakers", "max_speakers" };
    private readonly BearerTextEndpoints _text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01",
        providerOptionsEnvelope: true);

    public override bool IsSpeechModel(string model) => model == "chatterbox";
    public override bool IsTranscriptionModel(string model) => model is "kb-whisper-large" or "nb-whisper-large" or "pianissimo-sv" or "pianissimo-da";
    protected override bool ModelLessReranker => true;
    protected override bool FixedTranscriptionLanguage => true;
    protected override IReadOnlySet<string> TranscriptionQueryFields => Diarization;

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.StreamMessageAsync(request, headers, ct);

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
    {
        var payload = NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);
        if (payload.TryGetValue("tier", out var tier) && tier.ValueKind == JsonValueKind.String && tier.ValueEquals("async"))
            throw new ProviderRequestException("Grunden webhook batch jobs are not supported on this route.", 422);
        // The translated protocols use max_completion_tokens; Grunden's contract names it max_tokens.
        if (payload.Remove("max_completion_tokens", out var limit)) payload.TryAdd("max_tokens", limit);
        return payload;
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        var raw = await NativeHttp.GetAsync<JsonElement>(client, "models", _ => { }, ct);
        foreach (var item in Array(Property(raw, "data")))
        {
            if (String(item, "id") is not { Length: > 0 } id || Property(item, "deprecated").ValueKind == JsonValueKind.True) continue;
            var type = String(item, "endpoint") switch
            {
                "/v1/chat/completions" => "language", "/v1/embeddings" => "embedding", "/v1/rerank" => "reranking",
                "/v1/audio/transcriptions" => "transcription", "/v1/audio/speech" => "speech",
                _ => null
            };
            // The public token-price contract cannot represent Grunden's EUR rates.
            if (type is not null) yield return DescribeModel(item, id, type);
        }
    }

    protected override string TranscriptionPath(IReadOnlyDictionary<string, JsonElement> fields)
        => QueryHelpers.AddQueryString("audio/transcriptions", fields.Where(x => Diarization.Contains(x.Key))
            .Select(x => KeyValuePair.Create<string, string?>(x.Key, x.Value.ValueKind == JsonValueKind.String ? x.Value.GetString() : x.Value.GetRawText())));

    protected override string TranscriptText(JsonElement raw)
    {
        if (String(raw, "text") is { } text) return text;
        var segments = Property(raw, "segments");
        if (segments.ValueKind != JsonValueKind.Array) return base.TranscriptText(raw);
        return string.Join(' ', Array(segments).Select(segment => String(segment, "text")?.Trim()).Where(x => !string.IsNullOrEmpty(x)));
    }

    public override Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => TranscribeNativeAsync(model, request, headers, ct, null);

    internal async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct, IQueryCollection? query)
    {
        var format = request["response_format"].ToString();
        if (format is not ("" or "json" or "text" or "verbose_json"))
            throw new ProviderRequestException("Unsupported transcription response format.", 422);
        var options = Diarization.Where(name => query?.ContainsKey(name) == true)
            .ToDictionary(name => name, name => JsonSerializer.SerializeToElement(query![name].ToString()));
        using var upstream = await ForwardTranscriptionAsync(model, request, headers, ct, options, adaptResponseFormat: true);
        var raw = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        var text = TranscriptText(raw);
        var body = Copy(raw)!.AsObject();
        body["text"] = text;
        return new(HttpStatusCode.OK) { Content = format == "text" ? new StringContent(text, Encoding.UTF8, "text/plain") : JsonContent.Create(body, options: Json) };
    }
}
