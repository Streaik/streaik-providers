using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class MixlayerProviderRegistration
{
    public static IServiceCollection AddMixlayer(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, MixlayerProvider.Id, "https://mixlayer.ai/v1/");
        return services.AddProvider<MixlayerProvider>(MixlayerProvider.Id);
    }
}

internal sealed class MixlayerProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IResponsesProvider, IDecisionsProvider
{
    internal const string Id = "mixlayer";
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, providerOptionsEnvelope: true,
        legacyMetadata: true, observe: ReportedProviderCost.RemoveEcho);
    private readonly SystemOne systemOne = new(clients, credentials);

    protected override Action<object, HttpResponseMessage> ObserveTextResponse => ReportedProviderCost.RemoveEcho;
    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
        => NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);
    protected override Dictionary<string, JsonElement> EmbeddingPayload(OpenAIEmbeddingRequest request)
        => NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);

    protected override string ReadModelType(JsonElement model)
    {
        var id = String(model, "id") ?? "";
        var name = id[(id.LastIndexOf('/') + 1)..].ToLowerInvariant();
        return base.ReadModelType(model)?.ToLowerInvariant() switch
        {
            "decisions" or "systemone" or "classification" => "decision",
            "embeddings" => "embedding",
            null or "" or "model" or "llm" => name.Contains("embed") ? "embedding"
                : name.Contains("decider") || name.Contains("decision") || name.Contains("systemone") || name.StartsWith("jini") ? "decision" : "language",
            var type => type
        };
    }

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamResponseAsync(request, headers, ct);

    public async Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => (await DecideNativeAsync(request, headers, ct)).Deserialize<OpenAIDecisionResponse>(DecisionRequests.Json)!;

    internal async Task<JsonElement> DecideNativeAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        return await OpenAICompatibleDecisions.DecideNativeAsync(client, "decisions", ApiKey(), request, headers, ct);
    }

    public Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => systemOne.DecideAsync(request, headers, ct);

    private sealed class SystemOne(IHttpClientFactory factory, IProviderCredentials keys) : CompatibleSystemOne(factory, keys, Id)
    {
        protected override int QuestionLimit => 4096;
        protected override bool SupportsImages => true;
        protected override bool AcceptsOption(JsonProperty option) => option.Name == "assets" && option.Value.ValueKind == JsonValueKind.Object;

        protected override JsonElement BuildPayload(DecisionRequest request, JsonElement state, JsonElement images,
            JsonElement textState, Dictionary<string, object> questions)
        {
            var assets = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var option in DecisionRequests.Options(request, Id).Where(p => p.Name == "assets"))
                foreach (var asset in option.Value.EnumerateObject()) assets.Add(asset.Name, asset.Value);

            // SystemOne substitutes literal references in state values, not an out-of-band images array.
            if (images.ValueKind == JsonValueKind.Array)
            {
                var parts = new List<JsonElement>();
                var index = 0;
                foreach (var part in request.State)
                {
                    if (part is DecisionFilePart { Data: not DecisionFileText }) parts.Add(Reference(images[index++]));
                    else parts.Add(part is DecisionJsonPart json ? json.Value : JsonSerializer.SerializeToElement(DecisionRequests.PartText(part)));
                }
                while (index < images.GetArrayLength()) parts.Add(Reference(images[index++]));
                state = parts.Count == 1 ? parts[0] : JsonSerializer.SerializeToElement(parts, WireJson);
            }
            if (state.ValueKind is not (JsonValueKind.String or JsonValueKind.Object or JsonValueKind.Array))
                throw new ProviderRequestException("Mixlayer SystemOne requires text, object or array state.");
            return assets.Count == 0 ? base.BuildPayload(request, state, images, textState, questions)
                : JsonSerializer.SerializeToElement(new { model = request.Model, state, questions, assets }, WireJson);

            JsonElement Reference(JsonElement image)
            {
                var url = image.ValueKind == JsonValueKind.String ? image.GetString() : null;
                var format = url?.Split(',', 2)[0] switch
                {
                    "data:image/png;base64" => "png", "data:image/jpeg;base64" => "jpeg",
                    _ => throw new ProviderRequestException("Mixlayer SystemOne requires inline PNG or JPEG images.")
                };
                var reference = $"image_{Guid.NewGuid():N}";
                assets.Add(reference, JsonSerializer.SerializeToElement(new { format, data_base64 = url![(url.IndexOf(',') + 1)..] }));
                return JsonSerializer.SerializeToElement(reference);
            }
        }
    }
}
