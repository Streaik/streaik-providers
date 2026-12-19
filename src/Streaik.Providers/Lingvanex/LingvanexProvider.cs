using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Lingvanex;

public static class LingvanexRegistration
{
    public static IServiceCollection AddLingvanex(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, LingvanexProvider.Id, "https://api-b2b.backenster.com/b1/api/v3/");
        return services.AddProvider<LingvanexProvider>(LingvanexProvider.Id);
    }
}

internal sealed class LingvanexProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IChatCompletionsProvider, IModelListingProvider, INativeChatOptionsProvider
{
    internal const string Id = "lingvanex";
    private const string Prefix = "translate/";
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
        { "platform", "to", "data", "model", "messages", "input", "stream", "tools", "tool_choice", "response_format" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var result = await NativeHttp.GetAsync<JsonElement>(client, "getLanguages?platform=api&code=en_GB", Auth(key), ct);
        CheckError(result, key);
        var languages = Property(result, "result");
        if (languages.ValueKind != JsonValueKind.Array) throw new JsonException("Lingvanex returned no language list.");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var language in languages.EnumerateArray())
        {
            if (String(language, "full_code")?.Trim() is not { Length: > 0 } code || !ValidCode(code)
                || !Array(Property(language, "modes")).Any(mode => string.Equals(String(mode, "name"), "Translation", StringComparison.OrdinalIgnoreCase)
                    && Property(mode, "value").ValueKind == JsonValueKind.True) || !seen.Add(code)) continue;
            var name = String(language, "englishName")?.Trim();
            yield return new() { Id = Prefix + code, Name = "Translate to " + (string.IsNullOrEmpty(name) ? code : name),
                OwnedBy = "Lingvanex", Description = String(language, "codeName"), Type = "language", Tags = ["translate"] };
        }
    }

    public Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => TranslateAsync(request, headers, batch: false, ct);

    internal async Task<ChatCompletion> TranslateAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, bool batch, CancellationToken ct)
    {
        NativeTextTask.Validate(request);
        if (request.Messages.Any(message => message.ToolCalls?.Any() == true || message.ToolCallId is not null)
            || request.ToolChoiceOption is ChatCompletionNamedToolChoice || request.ToolChoice is not (null or "none"))
            throw new ProviderRequestException("Lingvanex supports text translation, not tools.", 422);
        if (!request.Model.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) || !ValidCode(request.Model[Prefix.Length..]))
            throw new ProviderRequestException("Select a Lingvanex translation target (translate/<language>).", 422);

        // The Responses bridge retains all user inputs; conversational routes translate the final user turn.
        var user = request.Messages.Where(message => message.Role == "user");
        var texts = (batch ? user : user.TakeLast(1)).SelectMany(message => message.Content.Text is { } text
            ? new[] { text } : (message.Content.Parts ?? []).Select(part => part is ChatMessageTextPart value ? value.Text
                : throw new ProviderRequestException("Lingvanex accepts text input only.", 422)))
            .Where(text => !string.IsNullOrWhiteSpace(text)).ToArray();
        if (texts.Length == 0) throw new ProviderRequestException("Lingvanex requires user text.");

        var payload = NativeMediaOptions.Read(Id, request.AdditionalProperties, Reserved, legacyMetadata: true);
        NativeMediaOptions.Set(payload, "platform", "api");
        NativeMediaOptions.Set(payload, "to", request.Model[Prefix.Length..]);
        NativeMediaOptions.Set<object>(payload, "data", texts.Length == 1 ? texts[0] : texts);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var result = await NativeHttp.PostAsync<object, JsonElement>(client, "translate", payload, Auth(key), headers, Json, ct);
        CheckError(result, key);
        var translated = Property(result, "result");
        var output = translated.ValueKind switch
        {
            JsonValueKind.String when texts.Length == 1 => translated.GetString()!,
            JsonValueKind.Array when translated.GetArrayLength() == texts.Length => string.Join('\n', translated.EnumerateArray().Select(x =>
                x.ValueKind == JsonValueKind.String ? x.GetString() : x.GetRawText())),
            _ => throw new JsonException("Lingvanex must return one translation per input text.")
        };
        return NativeTextTask.Result(request.Model, Id, output, NativeMediaOptions.SafeResult(result, key));
    }

    public IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => StreamTranslationAsync(request, headers, batch: false, ct);

    internal async IAsyncEnumerable<ChatCompletionUpdate> StreamTranslationAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, bool batch,
        [EnumeratorCancellation] CancellationToken ct)
    {
        yield return NativeTextTask.Completed(await TranslateAsync(request, headers, batch, ct));
    }

    private static bool ValidCode(string code) => code.Length is > 0 and <= 35 && code.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    private static Action<HttpRequestHeaders> Auth(string key) => headers => headers.Add("Authorization", key);

    private static void CheckError(JsonElement result, string key)
    {
        if (Property(result, "err") is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } error)
            throw new ProviderRequestException("Lingvanex: " + NativeMediaOptions.SafeResult(error, key).GetRawText(), 502);
    }
}
