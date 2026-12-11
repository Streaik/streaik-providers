using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.LectoAI;

public static class LectoAIProviderRegistration
{
    public static IServiceCollection AddLectoAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, LectoAIProvider.Id, "https://api.lecto.ai/");
        return services.AddProvider<LectoAIProvider>(LectoAIProvider.Id);
    }
}

internal sealed class LectoAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IChatCompletionsProvider, INativeChatOptionsProvider
{
    internal const string Id = "lectoai";
    private const string Prefix = "translate/";
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "stream", "messages", "texts", "to" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var key = credentials.GetApiKey(Id);
        if (string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var result = await NativeHttp.GetAsync<JsonElement>(client, "v1/translate/languages", Auth(key), ct);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in Array(Property(result, "languages")))
        {
            var code = String(row, "language_code")?.Trim();
            if (Property(row, "support_target").ValueKind == JsonValueKind.False || !IsLanguageCode(code) || !seen.Add(code!)) continue;
            var display = String(row, "display_name")?.Trim();
            yield return new() { Id = Prefix + code, Name = "Translate to " + (string.IsNullOrEmpty(display) ? code : display),
                Description = code, OwnedBy = "LectoAI", Type = "language" };
        }
    }

    public async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        NativeTextTask.Validate(request);
        var target = request.Model.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) ? request.Model[Prefix.Length..] : null;
        if (!IsLanguageCode(target)) throw new ProviderRequestException("Select a LectoAI target language (translate/<language>).", 422);

        var texts = request.Messages.Where(message => message.Role == "user").SelectMany(message => TextParts(message.Content))
            .Where(text => !string.IsNullOrWhiteSpace(text)).ToArray();
        if (texts.Length == 0) throw new ProviderRequestException("LectoAI translation requires user text.", 422);

        var payload = NativeMediaOptions.Read(Id, request.AdditionalProperties, Controls);
        NativeMediaOptions.Set(payload, "texts", texts);
        NativeMediaOptions.Set(payload, "to", new[] { target });
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var result = await NativeHttp.PostAsync<Dictionary<string, JsonElement>, JsonElement>(client, "v1/translate/text", payload, Auth(key), headers, Json, ct);
        var translations = Translations(result, target!).ToArray();
        if (translations.Length != texts.Length) throw new JsonException("LectoAI returned a different number of translations than requested.");
        return NativeTextTask.Result(request.Model, Id, string.Join('\n', translations), NativeMediaOptions.SafeResult(result, key));
    }

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        // LectoAI translates the batch in one call; the existing bridges frame the result.
        yield return NativeTextTask.Completed(await CompleteChatAsync(request, headers, ct));
    }

    private static IEnumerable<string> TextParts(ChatMessageContent content)
        => content.Text is { } text ? [text] : (content.Parts ?? []).Select(part => part is ChatMessageTextPart item
            ? item.Text : throw new ProviderRequestException("LectoAI accepts text input only.", 422));

    private static bool IsLanguageCode(string? value) => value is { Length: > 0 and <= 32 }
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static Action<HttpRequestHeaders> Auth(string key) => headers => headers.Add("X-API-Key", key);

    private static IEnumerable<string> Translations(JsonElement result, string target)
    {
        var translations = Property(result, "translations");
        if (translations.ValueKind == JsonValueKind.Object)
        {
            var selected = Property(translations, target);
            if (selected.ValueKind == JsonValueKind.Undefined)
            {
                var entries = translations.EnumerateObject().ToArray();
                selected = entries.Length == 1 ? entries[0].Value
                    : entries.FirstOrDefault(entry => entry.Name.Equals(target, StringComparison.OrdinalIgnoreCase)).Value;
            }
            translations = selected;
        }
        if (translations.ValueKind != JsonValueKind.Array) translations = Property(result, "translated_texts");
        if (translations.ValueKind != JsonValueKind.Array) throw new JsonException("LectoAI returned no translations array.");

        if (translations.GetArrayLength() == 1 && translations[0].ValueKind == JsonValueKind.Object)
        {
            var grouped = Property(translations[0], "translated_texts");
            if (grouped.ValueKind != JsonValueKind.Array) grouped = Property(translations[0], "texts");
            if (grouped.ValueKind == JsonValueKind.Array) translations = grouped;
        }
        return Array(translations).Select(item => item.ValueKind == JsonValueKind.String ? item.GetString()!
            : String(item, "translated_text") ?? String(item, "translatedText") ?? String(item, "translation") ?? String(item, "text")
            ?? throw new JsonException("LectoAI returned an invalid translation."));
    }
}
