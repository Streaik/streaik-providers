using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class OPInferenceRegistration
{
    public static IServiceCollection AddOPInference(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, OPInferenceProvider.Id, "https://api.opinference.com/v1/");
        return services.AddProvider<OPInferenceProvider>(OPInferenceProvider.Id);
    }
}

internal sealed class OPInferenceProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "opinference";
    // These affect inference, not routing, credentials, or the gateway's tool catalog.
    private static readonly HashSet<string> NativeGenerationOptions = new(StringComparer.Ordinal)
    {
        "stream_options", "temperature", "top_p", "reasoning_effort", "frequency_penalty", "presence_penalty", "seed",
        "max_tokens", "max_completion_tokens", "stop", "logit_bias", "logprobs", "top_logprobs", "response_format"
    };

    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.PostAsync<Dictionary<string, JsonElement>, ChatCompletion>(client, ChatEndpointPath,
            Payload(request, false), ChatAuth(), headers, Json, ct);
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        var key = ApiKey();
        await foreach (var frame in NativeHttp.StreamAsync<Dictionary<string, JsonElement>, JsonElement>(client, ChatEndpointPath,
            Payload(request, true), Bearer(key), headers, Json, static _ => false, ct))
        {
            var error = Property(frame, "error");
            if (error.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                throw new IOException(ProviderErrorText.Sanitize(String(error, "message"), [key]) is { Length: > 0 } message
                    ? $"OPInference stream failed: {message}" : "OPInference stream failed.");
            var update = frame.Deserialize<ChatCompletionUpdate>(Json) ?? throw new JsonException("OPInference returned an empty chat chunk.");
            if (update.Created == 0) update.Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            yield return update;
        }
    }

    private Dictionary<string, JsonElement> Payload(ChatCompletionOptions request, bool stream)
    {
        PrepareCompatibleRequest(request);
        var body = NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true, scopedOverrides: NativeGenerationOptions);
        if (stream) body.TryAdd("stream_options", JsonSerializer.SerializeToElement(new { include_usage = true }));
        return body;
    }
}
