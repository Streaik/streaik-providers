using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Tilde;

public static class TildeRegistration
{
    public static IServiceCollection AddTilde(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, TildeProvider.Id, "https://translate.tilde.ai/api/");
        return services.AddProvider<TildeProvider>(TildeProvider.Id);
    }
}

internal sealed class TildeProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IChatCompletionsProvider, IModelListingProvider, INativeChatOptionsProvider
{
    internal const string Id = "tilde";
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
        { "model", "engineId", "text", "stream", "messages", "input", "tools", "tool_choice", "response_format" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { Length: > 0 } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var result = await NativeHttp.GetAsync<JsonElement>(client, "engine", Auth(key), ct);
        var engines = Property(result, "engines");
        if (engines.ValueKind != JsonValueKind.Array) throw new JsonException("Tilde returned no engines array.");
        var seen = new HashSet<Guid>();
        foreach (var engine in engines.EnumerateArray())
        {
            if (String(engine, "id") is not { } id || !Guid.TryParse(id, out var guid) || guid == Guid.Empty
                || String(engine, "vendor") is not ("Tilde" or "TildeOpen") || String(engine, "status") != "Running"
                || !HasLanguages(engine, "sourceLanguages") || !HasLanguages(engine, "targetLanguages") || !seen.Add(guid)) continue;
            yield return new() { Id = id, Name = String(engine, "name") ?? id, OwnedBy = String(engine, "vendor")!,
                Type = "language", Tags = ["translate"] };
        }
    }

    public async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        NativeTextTask.Validate(request);
        if (request.Messages.Any(message => message.ToolCalls?.Any() == true || message.ToolCallId is not null)
            || request.ToolChoiceOption is ChatCompletionNamedToolChoice || request.ToolChoice is not (null or "none") || request.ResponseFormat is not null)
            throw new ProviderRequestException("Tilde supports text translation, not tools or response formats.", 422);
        if (!Guid.TryParse(request.Model, out var engine) || engine == Guid.Empty)
            throw new ProviderRequestException("Select a Tilde translation engine GUID.");

        string[] texts = [];
        foreach (var message in request.Messages)
        {
            var parts = message.Content.Text is { } text ? [text] : (message.Content.Parts ?? []).Select(part =>
                part is ChatMessageTextPart value ? value.Text : throw new ProviderRequestException("Tilde accepts text only.", 422)).ToArray();
            if (message.Role == "user") texts = parts.Where(value => !string.IsNullOrWhiteSpace(value)).ToArray();
        }
        if (texts.Length == 0) throw new ProviderRequestException("Tilde requires user text.");

        var payload = NativeMediaOptions.Read(Id, request.AdditionalProperties, Reserved);
        if (!payload.TryGetValue("trgLang", out var target) || target.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(target.GetString()))
            throw new ProviderRequestException("Tilde requires a nonempty native trgLang string.");
        NativeMediaOptions.Set(payload, "engineId", request.Model);
        NativeMediaOptions.Set(payload, "text", texts);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var result = await NativeHttp.PostAsync<object, JsonElement>(client, "translate/text", payload, Auth(key), headers, Json, ct);
        var translations = Property(result, "translations");
        if (translations.ValueKind != JsonValueKind.Array || translations.GetArrayLength() != texts.Length)
            throw new JsonException("Tilde must return one translation per input text.");
        var output = translations.EnumerateArray().Select(item => String(item, "translation") ?? throw new JsonException("Tilde returned an invalid translation."));
        return NativeTextTask.Result(request.Model, Id, string.Join('\n', output), NativeMediaOptions.SafeResult(result, key));
    }

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        yield return NativeTextTask.Completed(await CompleteChatAsync(request, headers, ct));
    }

    private static bool HasLanguages(JsonElement engine, string name) => Array(Property(engine, name))
        .Any(language => language.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(language.GetString()));

    private static Action<HttpRequestHeaders> Auth(string key) => headers => headers.Add("x-api-key", key);
}
