using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;

namespace Streaik.Providers.OpenAI;

public static class OpenAIRegistration
{
    public static IServiceCollection AddOpenAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, OpenAIProvider.Id, "https://api.openai.com/");
        return services.AddProvider<OpenAIProvider>(OpenAIProvider.Id, "X-Client-Request-Id");
    }
}

public sealed partial class OpenAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IChatCompletionsProvider, IResponsesProvider, IModelListingProvider, IImageProvider, ISpeechProvider, ITranscriptionProvider,
      IEmbeddingsProvider, IRealtimeTokenProvider, IRealtimeSessionProvider, IContainerFilesProvider, IStreamingImagesProvider,
      IOpenAIRealtimeProvider, IOpenAILiveSessionProvider, INativeAudioTranscriptionProvider, IStreamingTranscriptionProvider, IDecisionsProvider,
      ISkillReadProvider, ISkillUploadProvider, ISkillManagementProvider, INativeChatOptionsProvider
{
    public const string Id = "openai";

    public static bool IsAudioChatModel(string model) => model == "gpt-audio-1.5";

    public Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => PostAsync<ChatCompletionOptions, ChatCompletion>("v1/chat/completions", request, headers, JsonSerializerOptions.Web, ct);

    public IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => StreamAsync<ChatCompletionOptions, ChatCompletionUpdate>("v1/chat/completions", request, headers, JsonSerializerOptions.Web, _ => false, ct);

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = RequireKey();
        using var client = clients.CreateClient(Id);
        void Auth(HttpRequestHeaders target) => Authenticate(target, key);
        await PrepareInterpreterAttachmentsAsync(request, client, Auth, headers, ct);
        return await NativeHttp.PostAsync<ResponseRequest, ResponseResult>(client, "v1/responses", request, Auth, headers, ResponseJson.Default, ct);
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var key = RequireKey();
        using var client = clients.CreateClient(Id);
        void Auth(HttpRequestHeaders target) => Authenticate(target, key);
        await PrepareInterpreterAttachmentsAsync(request, client, Auth, headers, ct);
        await foreach (var part in NativeHttp.StreamAsync<ResponseRequest, ResponseStreamPart>(client, "v1/responses", request, Auth,
            headers, ResponseJson.Default, part => part.Type is "response.completed" or "response.failed" or "response.incomplete" or "error", ct))
            yield return part;
    }

    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct) => ListModelsAsync(new Dictionary<string, string>(), ct);

    public async IAsyncEnumerable<Model> ListModelsAsync(IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var key = credentials.GetApiKey(Id);
        if (string.IsNullOrWhiteSpace(key)) yield break;

        using var client = clients.CreateClient(Id);

        var page = await NativeHttp.GetAsync<ModelResponse>(
            client, "v1/models", h => Authenticate(h, key),
            ct, ProviderModelJson.Options);

        const string luna = "gpt-6-luna";
        Model? lunaDecision = null;
        var hasLunaDecision = false;
        var listedVoiceModels = new HashSet<string>(StringComparer.Ordinal);
        foreach (var model in page.Data.Where(a => a.ShutdownDate is null))
        {
            // Deprecated Audio API TTS models remain callable by ID but are no longer discoverable.
            if (model.Id is "tts-1" or "tts-1-hd" or "tts-1-1106" or "tts-1-hd-1106" or "gpt-4o-mini-tts"
                || model.Id.StartsWith("gpt-4o-mini-tts-", StringComparison.Ordinal)) continue;
            if (model.Id.StartsWith("gpt-live")
                && !model.Id.Contains("transcribe"))
            {
                model.Type = "audio";
                model.Tags = [.. (model.Tags ?? [])
                .Where(t => t != "realtime"), "realtime"];
            }
            else if (IsAudioChatModel(model.Id) || model.Id == "chat-latest"
                || model.Id.Contains("-search-api"))
            {
                model.Type = "language";
            }

            if (model.Id == luna)
            {
                if (string.Equals(model.Type?.Trim(), "decision", StringComparison.OrdinalIgnoreCase))
                    hasLunaDecision = true;
                else if (lunaDecision is null)
                {
                    lunaDecision = new Model { Id = luna, Type = "decision", OwnedBy = model.OwnedBy,
                        Created = model.Created, ContextWindow = model.ContextWindow };
                    if (model.Name is { } name) lunaDecision.Name = name;
                }
            }

            yield return model;
            if (!listedVoiceModels.Add(model.Id)) continue;
            foreach (var (voice, label) in OpenAIVoiceModels.List(model.Id))
            {
                yield return new Model
                {
                    Id = $"{model.Id}/{voice}", Name = $"{model.Name ?? model.Id} · {label}", Type = "audio",
                    Object = model.Object, OwnedBy = model.OwnedBy, Created = model.Created, Description = model.Description,
                    ContextWindow = model.ContextWindow, MaxTokens = model.MaxTokens, Pricing = model.Pricing,
                    Tags = [.. (model.Tags ?? []).Where(tag => tag != "voice"), "voice"]
                };
            }
        }

        // Luna supports both endpoints, but upstream may list only its language model.
        // Don't advertise it to callers who can't see it, or duplicate a native Decision entry.
        if (!hasLunaDecision && lunaDecision is not null) yield return lunaDecision;
        await foreach (var agent in ListManagedAgentModelsAsync(client, key, headers, ct)) yield return agent;
    }

    private async Task<TResult> PostAsync<TRequest, TResult>(string path, TRequest request, IReadOnlyDictionary<string, string> headers,
        JsonSerializerOptions json, CancellationToken ct)
    {
        var key = RequireKey();
        using var client = clients.CreateClient(Id);
        return await NativeHttp.PostAsync<TRequest, TResult>(client, path, request, h => Authenticate(h, key), headers, json, ct);
    }

    private async IAsyncEnumerable<TEvent> StreamAsync<TRequest, TEvent>(string path, TRequest request,
        IReadOnlyDictionary<string, string> headers, JsonSerializerOptions json, Func<TEvent, bool> terminal, [EnumeratorCancellation] CancellationToken ct)
    {
        var key = RequireKey();
        using var client = clients.CreateClient(Id);
        await foreach (var part in NativeHttp.StreamAsync(client, path, request, h => Authenticate(h, key), headers, json, terminal, ct))
            yield return part;
    }

    private string RequireKey() => credentials.GetApiKey(Id) is { } key && !string.IsNullOrWhiteSpace(key)
        ? key : throw new ProviderCredentialException(Id);

    private static void Authenticate(HttpRequestHeaders headers, string key)
        => headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
}
