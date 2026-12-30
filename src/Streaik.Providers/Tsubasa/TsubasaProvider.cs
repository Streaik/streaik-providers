using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class TsubasaRegistration
{
    public static IServiceCollection AddTsubasa(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, TsubasaProvider.Id, "https://api.tsubasa.sh/v1/");
        return services.AddProvider<TsubasaProvider>(TsubasaProvider.Id);
    }
}

internal sealed class TsubasaProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "tsubasa";
    protected override string ReadModelType(JsonElement model) => "language";
    protected override void PrepareCompatibleRequest(ChatCompletionOptions request) { } // store:false is explicitly supported.

    protected override object BuildCompatiblePayload(ChatCompletionOptions request, bool stream)
    {
        var body = NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true,
            scopedOverrides: new HashSet<string> { "reasoning_effort" });
        if (request.Temperature is < 0 or > 2 || request.TopP is <= 0 or > 1 || request.FrequencyPenalty is < -2 or > 2
            || request.PresencePenalty is < -2 or > 2 || request.Seed is < 0 or > 9007199254740991 || request.User?.Length > 256
            || request.Store == true || request.NumberOfChoices is not (null or 1) || request.MaxTokens is <= 0
            || request.MaxCompletionTokens is <= 0 || request.MaxTokens != null && request.MaxCompletionTokens != null)
            throw new ProviderRequestException("Invalid Tsubasa sampling or completion settings. Supply only one positive token limit.");
        if (body.TryGetValue("reasoning_effort", out var effort) && (request.Model != "tsubasa-pro"
            || effort.ValueKind != JsonValueKind.String || effort.GetString() is not ("low" or "medium" or "high")))
            throw new ProviderRequestException("Tsubasa reasoning requires tsubasa-pro and low, medium or high effort.", 422);
        if (body.TryGetValue("stop", out var stop))
        {
            JsonElement[] stops = stop.ValueKind == JsonValueKind.Array ? Array(stop).ToArray() : [stop];
            if (stops.Length is < 1 or > 4 || stops.Any(s => s.ValueKind != JsonValueKind.String || s.GetString()!.Length is < 1 or > 1024))
                throw new ProviderRequestException("Tsubasa accepts one to four nonempty stop strings of up to 1024 characters.");
        }
        if (body.GetValueOrDefault("tools") is { ValueKind: JsonValueKind.Array } tools && tools.GetArrayLength() == 0) body.Remove("tools");
        if (body.Keys.Any(k => k is not ("model" or "messages" or "temperature" or "top_p" or "presence_penalty" or "frequency_penalty"
            or "seed" or "user" or "max_tokens" or "max_completion_tokens" or "n" or "store" or "reasoning_effort" or "stream" or "stop" or "stream_options"))
            || request.StreamOptions?.IncludeObfuscation != null || request.StreamOptions?.AdditionalProperties?.Count > 0)
            throw new ProviderRequestException("Tsubasa supports only text Chat Completions without tools or structured output.", 422);
        var messages = Array(body.GetValueOrDefault("messages")).ToArray();
        if (messages.Length is < 1 or > 256) throw new ProviderRequestException("Tsubasa requires 1–256 messages.");
        body["messages"] = JsonSerializer.SerializeToElement(messages.Select(TextMessage));
        if (stream) body["stream_options"] = JsonSerializer.SerializeToElement(new { include_usage = true });
        else body.Remove("stream_options");
        return body;
    }

    private static object TextMessage(JsonElement message)
    {
        var role = String(message, "role");
        if (role is not ("system" or "user" or "assistant") || message.EnumerateObject().Any(p => p.Name is not ("role" or "content")))
            throw new ProviderRequestException("Tsubasa accepts system, user and assistant text messages only.", 422);
        var value = Property(message, "content");
        var content = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Array when value.GetArrayLength() > 0 => string.Concat(Array(value).Select(part =>
                String(part, "type") == "text" && String(part, "text") is { } text ? text
                    : throw new ProviderRequestException("Tsubasa accepts text parts only.", 422))),
            _ => throw new ProviderRequestException("Tsubasa requires text content.", 422)
        };
        return new { role, content };
    }
}
