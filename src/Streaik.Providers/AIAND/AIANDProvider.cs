using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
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

public static class AIANDRegistration
{
    public static IServiceCollection AddAIAND(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, AIANDProvider.Id, (_, client) =>
        {
            client.BaseAddress = new Uri("https://api.aiand.com/v1/");
            client.DefaultRequestHeaders.Add("X-Aiand-Metrics", "true");
        });
        return services.AddProvider<AIANDProvider>(AIANDProvider.Id);
    }
}

internal sealed partial class AIANDProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IResponsesProvider, IMessagesProvider,
      IDecisionsProvider, ITranscriptionProvider, INativeAudioTranscriptionProvider, IVideoProvider
{
    internal const string Id = "aiand";
    public bool UsesScopedChatOptions => true;
    protected override bool AcceptChatOptionEnvelopes => true;
    protected override Action<object, HttpResponseMessage> ObserveTextResponse => Observe;
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01",
        providerOptionsEnvelope: true, legacyMetadata: true, observe: Observe);
    private readonly CompatibleTranscriptionEndpoints transcripts = new(clients, credentials, Id, path: "audio/transcriptions",
        batchResponseFormat: "json", acceptPlainText: true, legacyMetadata: true, includeResponseMetadata: true,
        sanitizeResponseMetadata: true, billedCost: HeaderCost, prepareFields: fields =>
        {
            if (fields.Keys.Any(k => k is not ("language" or "prompt" or "temperature" or "response_format")) ||
                fields.TryGetValue("response_format", out var format) && format.ToString() is not ("json" or "text"))
                throw new ProviderRequestException("ai& supports JSON or text transcription without timestamps.", 422);
        });

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { Length: > 0 } key) yield break;
        using var client = CreateClient();
        var seen = new HashSet<(string, string)>();
        foreach (var (path, type) in new[] { ("models", "language"), ("models?operation=transcription", "transcription"),
                     ("models?operation=decisions", "decision"), ("videos/models", "video") })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            Bearer(key)(request.Headers);
            using var response = await client.SendAsync(request, ct);
            if (type != "language" && response.StatusCode == System.Net.HttpStatusCode.Forbidden) continue;
            await NativeHttp.EnsureSuccessAsync(response, request, client.DefaultRequestHeaders, ct);
            var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
            foreach (var row in Array(Property(body, "data")))
            {
                if (String(row, "id") is not { Length: > 0 } model) continue;
                var operations = Array(Property(row, "operations")).Select(op => op.ToString() switch
                {
                    "chat" => "language", "decisions" => "decision", "transcription" => "transcription", _ => null
                });
                foreach (var kind in type == "video" ? new[] { type } : operations.Prepend(type))
                    if (kind is not null && seen.Add((model, kind)))
                        yield return new Model { Id = model, Name = String(row, "name") ?? model, Type = kind,
                            OwnedBy = String(row, "owned_by") ?? Id, Description = String(row, "description"),
                            ContextWindow = ReadContextWindow(row), MaxTokens = ProviderModelJson.ReadInt32(row, "max_output_tokens"),
                            Created = ProviderModelJson.ReadCreated(row) };
            }
        }
    }

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(request, headers, ct);
    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateMessageAsync(request, headers, ct);
    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamMessageAsync(request, headers, ct);
    public override IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => StreamWithMetrics<ChatCompletionUpdate>(ChatEndpointPath, BuildCompatiblePayload(request, true), headers, Json, ct);
    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => StreamWithMetrics<ResponseStreamPart>("responses", NativeOptionsPayload.Build(request, Id, ResponseJson.Default, true,
            mediaOptions: true, legacyMetadata: true), headers, ResponseJson.Default, ct);

    public async Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        Dictionary<string, JsonElement>? metadata = null;
        var result = await OpenAICompatibleDecisions.DecideAsync(client, "decisions", ApiKey(), request, headers, ct,
            observeHeaders: h => metadata = Receipt(h.GetValueOrDefault));
        (result.AdditionalProperties ??= [])["providerMetadata"] = JsonSerializer.SerializeToElement(metadata);
        return result;
    }

    public async Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        Dictionary<string, JsonElement>? metadata = null;
        var result = await OpenAICompatibleDecisions.DecideAsync(client, "decisions", ApiKey(), Id, request, headers, ct,
            sanitizeMetadata: true, observeHeaders: h => metadata = Receipt(h.GetValueOrDefault));
        if (metadata?.TryGetValue("gateway", out var gateway) == true) (result.ProviderMetadata ??= [])["gateway"] = gateway;
        return result;
    }

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => transcripts.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request["stream"] == "true") throw new ProviderRequestException("ai& transcription does not stream.", 422);
        return transcripts.NativeAsync(model, request, headers, ct);
    }
}
