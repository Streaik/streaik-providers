using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class LLMKiwiRegistration
{
    public static IServiceCollection AddLLMKiwi(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, LLMKiwiProvider.Id, "https://api.llm.kiwi/v1/");
        return services.AddProvider<LLMKiwiProvider>(LLMKiwiProvider.Id);
    }
}

internal sealed class LLMKiwiProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id, errorCode: body => String(Property(body, "error"), "code")), INativeChatOptionsProvider
{
    internal const string Id = "llmkiwi";
    protected override string ReadModelType(JsonElement model) => "language";

    protected override object BuildCompatiblePayload(ChatCompletionOptions request, bool stream)
    {
        var body = NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);
        if (body.Remove("max_completion_tokens", out var limit)) body.TryAdd("max_tokens", limit);
        body.Remove("stream_options"); // Kiwi provides usage when available, without OpenAI's opt-in.
        return body;
    }
}
