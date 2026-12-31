using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class OyuRegistration
{
    public static IServiceCollection AddOyu(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, OyuProvider.Id, "https://api.oyu.so/v1/");
        return services.AddProvider<OyuProvider>(OyuProvider.Id);
    }
}

internal sealed class OyuProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : TranslationSpeechProvider(clients, credentials, Id, "tsuurAI", "anir",
        ["official_female", "official_male", "simple_female", "simple_male"], false), IResponsesProvider, IImageModelRoutingProvider
{
    internal const string Id = "oyu";
    private readonly BearerTextEndpoints responses = new(clients, credentials, Id, providerOptionsEnvelope: true, legacyMetadata: true,
        prepare: (_, body) =>
        {
            if (body.GetValueOrDefault("previous_response_id").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) || body.ContainsKey("conversation"))
                throw new ProviderRequestException("Oyu requires inline history.", 422);
            if (Array(body.GetValueOrDefault("tools")).Any(t => String(t, "type") == "mcp")) throw new ProviderRequestException("Hosted MCP is not supported.", 422);
            if (body.GetValueOrDefault("store").ValueKind == JsonValueKind.False) body.Remove("store");
        });
    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => responses.CreateResponseAsync(request, headers, ct);
    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => responses.StreamResponseAsync(request, headers, ct);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        var models = new Dictionary<string, Model>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in Array(Property(await FetchModelsAsync(ApiKey(), ct), "data")))
            if (String(row, "id") is { Length: > 0 } model)
                models.TryAdd(model, new() { Id = model, Name = model, OwnedBy = String(row, "owned_by") ?? Id, Type = "language" });
        foreach (var (name, type) in new[] { ("oyuLLM", "language"), ("orchu", "language"), ("tAiL", "language"), ("anir", "transcription"), ("tsuurAI", "speech"), ("shidten", "image") })
        {
            models.TryAdd(name, new() { Id = name, Name = name, Type = type, OwnedBy = Id });
            models[name].Type = type;
        }
        models["orchu"].Tags = ["translate"];
        foreach (var model in models.Values.Concat(Voices(models["tsuurAI"].Id))) yield return model;
    }

    protected override object SpeechBody(AudioSpeechRequest request, string? voice) => new { text = request.Input, voice };
    protected override bool IsTask(ChatCompletionOptions request) => request.Model.Equals("tAiL", StringComparison.OrdinalIgnoreCase)
        || request.Model.Equals("orchu", StringComparison.OrdinalIgnoreCase) && Options(Id, request.AdditionalProperties, "source", "target", "texts", "preserve_format").Count != 0;

    protected override async Task<ChatCompletion> RunAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        var key = ApiKey();
        if (!request.Model.Equals("orchu", StringComparison.OrdinalIgnoreCase))
        {
            var page = Page(request, true);
            using var form = new MultipartFormDataContent();
            AddFile(form, "file", new MemoryStream(page.Bytes), page.Mime, "page." + page.Mime.Split('/')[1]);
            var raw = SafeResult(await JsonAsync<JsonElement>(client, HttpMethod.Post, "ocr", form, "Bearer", key, headers, ct), key);
            return NativeTextTask.Result(request.Model, Id, String(raw, "text") ?? throw new JsonException("Missing tAiL text."), raw);
        }
        var body = Options(Id, request.AdditionalProperties, "source", "target", "texts", "preserve_format");
        if (!body.ContainsKey("texts"))
        {
            var user = request.Messages.LastOrDefault(m => m.Role == "user") ?? throw new ProviderRequestException("Orchu requires text.");
            Set(body, "text", NativeTextTask.Text(user.Content));
        }
        var result = SafeResult(await NativeHttp.PostAsync<object, JsonElement>(client, "translations", body, Bearer(key), headers, Json, ct), key);
        var text = String(result, "translation") ?? (Property(result, "translations") is { ValueKind: JsonValueKind.Array } batch
            ? string.Join('\n', batch.EnumerateArray().Select(t => t.GetString())) : throw new JsonException("Missing Orchu result."));
        return NativeTextTask.Result(request.Model, Id, text, result);
    }

    public Task<bool> IsImageModelAsync(string model, CancellationToken ct) => Task.FromResult(model.Equals("shidten", StringComparison.OrdinalIgnoreCase));
    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("Shidten requires one portrait.", 422);
    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!request.Model.Equals("shidten", StringComparison.OrdinalIgnoreCase) || (request.ImageFiles?.Length ?? 0) + (request.Images?.Length ?? 0) != 1 || request.MaskFile != null || request.Mask != null)
            throw new ProviderRequestException("Shidten requires one unmasked portrait.");
        var fields = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        Set(fields, "model", "shidten");
        using var form = new MultipartFormDataContent();
        AddFields(form, ToObject(fields.Where(p => p.Key is "model" or "prompt" or "gender" or "outfit" or "emotion" or "glasses" or "size" or "n" or "seed").ToDictionary()));
        if (request.ImageFiles is [var file]) AddFile(form, "image", file);
        else AddDataImage(form, "image", request.Images!.Single().ImageUrl);
        using var client = CreateClient();
        var raw = await JsonAsync<JsonElement>(client, HttpMethod.Post, "images/edits", form, "Bearer", ApiKey(), headers, ct);
        return CompatibleImageGeneration.ReadResult(SafeResult(raw, ApiKey()), Id, "jpeg", true);
    }
}
