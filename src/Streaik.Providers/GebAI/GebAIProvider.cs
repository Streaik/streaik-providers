using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.GebAI;

public static class GebAIRegistration
{
    public static IServiceCollection AddGebAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, GebAIProvider.Id, "https://api.gebai.ca/v2/");
        return services.AddProvider<GebAIProvider>(GebAIProvider.Id, "Idempotency-Key");
    }
}

internal sealed class GebAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id, errorCode: body => String(Property(body, "error"), "code")), INativeChatOptionsProvider
{
    internal const string Id = "gebai";
    protected override bool AcceptChatOptionEnvelopes => true;
    protected override string ReadModelType(JsonElement model) => "language";

    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var result = await base.CompleteChatAsync(request, headers, ct);
        CheckError(result.AdditionalProperties);
        return result;
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        (request.StreamOptions ??= new()).IncludeUsage ??= true;
        await foreach (var part in base.StreamChatAsync(request, headers, ct))
        {
            CheckError(part.AdditionalProperties);
            yield return part;
        }
    }

    // Both buffered keepalives and SSE may commit a successful HTTP status before failing.
    private static void CheckError(Dictionary<string, JsonElement>? fields)
    {
        if (fields?.GetValueOrDefault("error") is { ValueKind: JsonValueKind.Object } error)
            throw new ProviderRequestException(String(error, "message") ?? "Geb AI generation failed.", 502);
    }
}
