using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class HatzAIRegistration
{
    public static IServiceCollection AddHatzAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, HatzAIProvider.Id, "https://ai.hatz.ai/v1/");
        return services.AddProvider<HatzAIProvider>(HatzAIProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class HatzAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : BearerTextEndpoints(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01",
        messagesPath: "anthropic/messages", responsesPath: "openai/responses", providerOptionsEnvelope: true, legacyMetadata: true,
        scopedResponseOverrides: ApplicationMetadata, scopedMessageOverrides: ApplicationMetadata),
      IModelListingProvider, INativeChatOptionsProvider
{
    internal const string Id = "hatzai";
    private static readonly HashSet<string> ApplicationMetadata = new(StringComparer.Ordinal) { "metadata" };
    public bool UsesScopedChatOptions => true;

    protected override Action<HttpRequestHeaders> Auth()
    {
        var key = ConfiguredApiKey();
        if (string.IsNullOrWhiteSpace(key)) throw new ProviderCredentialException(Id);
        return headers => headers.Add("x-api-key", key);
    }

    internal static object? ResponseToolChoice(ChatCompletionToolChoice? choice)
    {
        if (choice is not ChatCompletionNamedToolChoice named) return choice is null
            ? null : JsonSerializer.SerializeToElement<ChatCompletionToolChoice>(choice, JsonSerializerOptions.Web);
        // Responses uses a flat function name. Keep extensions in both the outer and inner objects.
        var fields = named.AdditionalProperties is { } extensions
            ? new Dictionary<string, JsonElement>(extensions, StringComparer.Ordinal) : new(StringComparer.Ordinal);
        fields["type"] = JsonSerializer.SerializeToElement("function");
        if (named.Function?.Name is { Length: > 0 } name) fields["name"] = JsonSerializer.SerializeToElement(name);
        if (named.Function?.AdditionalProperties is { Count: > 0 } nested) fields["function"] = JsonSerializer.SerializeToElement(nested);
        return fields;
    }

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        using var client = CreateClient();
        var body = await NativeHttp.GetAsync<JsonElement>(client, "chat/models", Auth(), ct);
        var rows = body.ValueKind == JsonValueKind.Array ? body : Property(body, "models");
        if (rows.ValueKind == JsonValueKind.Undefined) rows = Property(body, "data");
        if (rows.ValueKind != JsonValueKind.Array) throw new JsonException("HatzAI returned an invalid model catalog.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows.EnumerateArray())
            if ((String(row, "name") ?? String(row, "id")) is { } model && !string.IsNullOrWhiteSpace(model)
                && Property(row, "active").ValueKind != JsonValueKind.False && seen.Add(model))
                yield return new() { Id = model, Name = String(row, "display_name") ?? model, Type = "language",
                    Description = String(row, "description"), OwnedBy = String(row, "developer") ?? String(row, "owned_by") ?? Id };
    }
}
