using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class ZaiProviderRegistration
{
    public static IServiceCollection AddZai(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ZaiProvider.Id, "https://api.z.ai/api/");
        PublicMediaDelivery.AddClient(services, ZaiProvider.Assets);
        return services.AddProvider<ZaiProvider>(ZaiProvider.Id, "Accept-Language");
    }
}

internal sealed partial class ZaiProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id, Paas), INativeChatOptionsProvider, IImageModelRoutingProvider,
      IStreamingImagesProvider, IVideoProvider, IChatAudioRoutingProvider, ITranscriptionProvider,
      INativeAudioTranscriptionProvider, IStreamingTranscriptionProvider
{
    private readonly CompatibleTranscriptionEndpoints transcription = new(clients, credentials, Id, Paas + "audio/transcriptions",
        includeResponseMetadata: true, batchResponseFormat: null, sanitizeResponseMetadata: true);
    internal const string Id = "zai";
    internal const string Assets = Id + "-assets";
    private const string Paas = "paas/v4/";
    private const string Translation = "general_translation";
    private const string Slides = "slides_glm_agent";
    private const string Vidu = "vidu_template_agent";
    private const string AgentPrefix = "agents/";
    private static readonly string[] GlmModels = ["glm-5.4", "glm-5.3", "glm-5.3-flash", "glm-5.3-flashx", "glm-5.2"];
    private static readonly (string Id, string Name)[] Agents =
        [(Translation, "General Translation Agent"), (Slides, "GLM Slide/Poster Agent"), (Vidu, "Special Effects Video Agent")];

    internal static bool IsAgentModel(string model)
        => model.StartsWith(AgentPrefix, StringComparison.Ordinal) && Agents.Any(agent => agent.Id == model[AgentPrefix.Length..]);

    internal static bool IsMultimodalGlm(string model) => model == "glm-5.4";

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        foreach (var model in GlmModels)
        {
            ct.ThrowIfCancellationRequested();
            yield return new() { Id = model, Name = model, OwnedBy = "z.ai", Type = "language",
                ContextWindow = model is "glm-5.4" or "glm-5.2" ? 1_000_000 : null,
                MaxTokens = model == "glm-5.4" ? 128_000 : null };
        }
        foreach (var (id, name) in Agents)
        {
            ct.ThrowIfCancellationRequested();
            yield return new() { Id = AgentPrefix + id, Name = name, OwnedBy = "z.ai", Type = "language", Tags = ["agent"] };
        }
    }

    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (IsAgentModel(request.Model)) return await CompleteAgentAsync(request, headers, ct);
        using var client = CreateClient();
        var key = ApiKey();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, ChatEndpointPath, GlmPayload(request, false), Bearer(key), headers, Json, ct);
        CheckGlmResponse(raw, key);
        var safe = NativeMediaOptions.SafeResult(raw, key);
        var result = safe.Deserialize<ChatCompletion>(Json) ?? throw new JsonException("Z.AI returned no chat completion.");
        (result.AdditionalProperties ??= new())["providerMetadata"] = JsonSerializer.SerializeToElement(
            NativeMediaOptions.Metadata(Id, new { raw = safe, headers = NativeHttp.SafeResponseMetadataHeaders(upstream) }), Json);
        return result;
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (IsAgentModel(request.Model))
        {
            await foreach (var part in StreamAgentChatAsync(request, headers, ct)) yield return part;
            yield break;
        }
        using var client = CreateClient();
        var key = ApiKey();
        var sawFinish = false;
        await foreach (var raw in NativeHttp.StreamAsync<Dictionary<string, JsonElement>, JsonElement>(client, ChatEndpointPath,
            GlmPayload(request, true), Bearer(key), headers, Json, _ => false, ct, () => sawFinish))
        {
            CheckGlmResponse(raw, key);
            var safe = NativeMediaOptions.SafeResult(raw, key);
            var part = safe.Deserialize<ChatCompletionUpdate>(Json) ?? throw new JsonException("Z.AI returned no chat update.");
            sawFinish |= part.Choices?.Any(choice => !string.IsNullOrEmpty(choice.FinishReason)) == true;
            // Preserve extension fields/counters on the native chunk as well as on bridged routes.
            (part.AdditionalProperties ??= new())["providerMetadata"] = JsonSerializer.SerializeToElement(
                NativeMediaOptions.Metadata(Id, new { raw = safe }), Json);
            yield return part;
        }
    }

    private static Dictionary<string, JsonElement> GlmPayload(ChatCompletionOptions request, bool stream)
    {
        if (!GlmModels.Contains(request.Model, StringComparer.Ordinal)) throw new ProviderRequestException("Unknown Z.AI chat model.", 422);
        var body = NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true);
        body.Remove("store");
        if (body.Remove("max_completion_tokens", out var max)) body["max_tokens"] = max;
        if (!body.ContainsKey("reasoning_effort"))
        {
            var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, GlmControls);
            if (options.TryGetValue("reasoning_effort", out var effort)) body.Add("reasoning_effort", effort);
        }
        // The shared chat bridge uses the OpenAI file part. Z.AI expects a URL block.
        if (body.TryGetValue("messages", out var messages) && messages.ValueKind == JsonValueKind.Array)
        {
            var wire = (JsonArray)Copy(messages)!;
            foreach (var message in wire.OfType<JsonObject>())
                if (message["content"] is JsonArray parts)
                    for (var i = 0; i < parts.Count; i++)
                    {
                        if (parts[i] is not JsonObject part || (string?)part["type"] != "file" || part["file"] is not JsonObject file) continue;
                        var url = NodeString(file["file_url"]) ?? NodeString(file["file_data"]);
                        if (string.IsNullOrWhiteSpace(url)) throw new ProviderRequestException("Z.AI chat files need a URL or data URL.", 422);
                        var type = url.StartsWith("data:video/", StringComparison.OrdinalIgnoreCase)
                            || (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http"
                                && Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() is ".mp4" or ".mov" or ".webm") ? "video_url" : "file_url";
                        parts[i] = new JsonObject { ["type"] = type, [type] = new JsonObject { ["url"] = url } };
                    }
            NativeMediaOptions.Set(body, "messages", wire);
        }
        return body;
    }

    private static readonly HashSet<string> GlmControls = new(StringComparer.OrdinalIgnoreCase) { "model", "messages", "stream" };

    private static string? NodeString(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static void CheckGlmResponse(JsonElement raw, string key)
    {
        if (ErrorMessage(raw, key) is { } message) throw ZaiUpstreamError(message);
    }

    private static UpstreamHttpException ZaiUpstreamError(string message) => new(System.Net.HttpStatusCode.BadGateway, message);

    private static string? ErrorMessage(JsonElement raw, string key)
    {
        var error = Property(raw, "error");
        if (error.ValueKind is JsonValueKind.Object or JsonValueKind.String || String(raw, "status") is "failed" or "FAIL"
            || (Property(raw, "code").ValueKind is JsonValueKind.Number or JsonValueKind.String && String(raw, "message") is not null))
            return ProviderErrorText.Sanitize(String(error, "message") ?? (error.ValueKind == JsonValueKind.String ? error.GetString() : null)
                ?? String(raw, "message") ?? "Z.AI request failed.", [key]) ?? "Z.AI request failed.";
        return null;
    }
}
