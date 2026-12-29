using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class AlbastarRegistration
{
    public static IServiceCollection AddAlbastar(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, AlbastarProvider.Id, "https://api.albastov.com/v1/");
        PublicMediaDelivery.AddClient(services, AlbastarProvider.Assets);
        InferenceResponseHeaders.Register(services, AlbastarProvider.Id, "X-Request-Id", "X-Trace-Id", "Server-Timing", "X-Should-Retry");
        return services.AddProvider<AlbastarProvider>(AlbastarProvider.Id, "Idempotency-Key", "X-Queue-Timeout", "X-LLM-Load", "X-Request-Id");
    }
}

internal sealed partial class AlbastarProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id, errorCode: ErrorCode), INativeChatOptionsProvider,
      IChatAudioRoutingProvider, ISpeechProvider, ITranscriptionProvider, IImageModelRoutingProvider, IVideoProvider
{
    internal const string Id = "albastar";
    internal const string Assets = "albastar-assets";
    protected override bool AcceptChatOptionEnvelopes => true;
    private static string? ErrorCode(JsonElement body) => String(Property(body, "error"), "code") ?? String(body, "code");

    // Queue heartbeats can commit HTTP 200 before the upstream knows whether a call succeeded.
    protected override Action<object, HttpResponseMessage> ObserveTextResponse => (part, _) =>
    {
        var extra = part switch
        {
            ChatCompletion completion => completion.AdditionalProperties,
            ChatCompletionUpdate chunk => chunk.AdditionalProperties,
            _ => null
        };
        if (extra?.TryGetValue("error", out var error) == true && error.ValueKind == JsonValueKind.Object)
        {
            var status = String(error, "code") == "queue_timeout" ? System.Net.HttpStatusCode.ServiceUnavailable : System.Net.HttpStatusCode.BadGateway;
            throw new UpstreamHttpException(status, ProviderErrorText.Sanitize(String(error, "message"), [ApiKey()]) ?? "Albastar chat failed.");
        }
    };

    private static bool Music(string model) => model is "ace" or "yue2";
    public bool IsSpeechModel(string model) => Music(model) || model is "kokoro" or "omnivoice" || model.StartsWith("kokoro/", StringComparison.Ordinal);
    public bool IsTranscriptionModel(string model) => model == "parakeet";
    internal string? MediaType(string model) => IsSpeechModel(model) ? "speech" : IsTranscriptionModel(model) ? "transcription"
        : model switch { "ltx-2.3" => "video", "zimage-turbo" or "flux-dev" or "minimax-h3-image" => "image", _ => null };
    public Task<bool> IsImageModelAsync(string model, CancellationToken ct)
        => Task.FromResult(MediaType(model) == "image");

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = CreateClient();
        var seen = new HashSet<(string, string)>();
        foreach (var route in new[] { "models", "media/models", "music/models" })
        {
            JsonElement page;
            try
            {
                page = await NativeHttp.GetAsync<JsonElement>(client, route, route == "music/models" ? _ => { } : Bearer(key), ct);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Forbidden)
            {
                // llm and media:read are independent scopes.
                continue;
            }
            foreach (var item in Array(Property(page, route == "models" ? "data" : "models")))
            {
                if (String(item, "id") is not { Length: > 0 } id) continue;
                var facts = Property(item, "facts");
                var type = route switch
                {
                    "models" => "language",
                    "music/models" => "speech",
                    _ => String(item, "kind")
                };
                if (type is not ("language" or "speech" or "transcription" or "image" or "video")) continue;
                if (type == "speech" && (route == "music/models" ? !Music(id) : id is not ("kokoro" or "omnivoice"))) continue;
                if (!seen.Add((id, type))) continue;
                yield return new() { Id = id, Type = type, Name = String(facts, "name") ?? String(item, "label") ?? id,
                    OwnedBy = "Albastar", Description = String(item, "notes"), Created = ProviderModelJson.ReadCreated(item),
                    ContextWindow = ReadContextWindow(item) ?? ReadContextWindow(facts) };
                if (type != "speech" || id != "kokoro") continue;
                var voice = Property(Property(item, "params"), "voice");
                foreach (var value in Array(Property(voice, "values")))
                    if (value.ValueKind == JsonValueKind.String && value.GetString() is { } name && NativeVideoMedia.ValidId(name)
                        && seen.Add(($"{id}/{name}", type)))
                        yield return new() { Id = $"{id}/{name}", Type = type, Name = name, OwnedBy = "Albastar", Tags = ["voice"] };
            }
        }
    }
}
