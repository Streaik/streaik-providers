using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.GoogleTranslate;

public static class GoogleTranslateProviderRegistration
{
    public static IServiceCollection AddGoogleTranslate(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, GoogleTranslateProvider.Id, "https://translation.googleapis.com/");
        return services.AddProvider<GoogleTranslateProvider>(GoogleTranslateProvider.Id);
    }
}

internal sealed class GoogleTranslateProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IChatCompletionsProvider, INativeChatOptionsProvider
{
    internal const string Id = "googletranslate";
    private const string Path = "language/translate/v2";
    private const string Prefix = "translate/";
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "stream", "messages", "q", "target", "key", "api_key", "apiKey" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var key = credentials.GetApiKey(Id);
        if (string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var raw = await NativeHttp.GetAsync<JsonElement>(client, Path + "/languages?target=en", h => h.Add("X-Goog-Api-Key", key), ct);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in Array(Property(Property(raw, "data"), "languages")))
            if (String(row, "language") is { } code && LanguageCode(code) && seen.Add(code))
                yield return new() { Id = Prefix + code, Name = "Translate to " + (String(row, "name") ?? code),
                    Description = code, OwnedBy = "Google Translate", Type = "language", Tags = [code.ToLowerInvariant(), "translate"] };
    }

    public async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        NativeTextTask.Validate(request);
        var target = request.Model.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) ? request.Model[Prefix.Length..] : "";
        if (!LanguageCode(target)) throw new ProviderRequestException("Select a Google Translate target language (translate/<language>).", 422);
        var latest = request.Messages.LastOrDefault(message => message.Role == "user");
        var input = latest is null ? null : latest.Content.Text ?? string.Join('\n', (latest.Content.Parts ?? []).Select(part =>
            part is ChatMessageTextPart text ? text.Text : throw new ProviderRequestException("Google Translate accepts text input only.", 422)));
        if (string.IsNullOrWhiteSpace(input)) throw new ProviderRequestException("Google Translate requires text in the latest user message.", 422);

        var fields = NativeMediaOptions.Read(Id, request.AdditionalProperties, Controls);
        NativeMediaOptions.Set(fields, "q", new[] { input });
        NativeMediaOptions.Set(fields, "target", target);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var raw = await NativeHttp.PostAsync<Dictionary<string, JsonElement>, JsonElement>(client, Path, fields,
            h => h.Add("X-Goog-Api-Key", key), headers, Json, ct);
        var translations = Property(Property(raw, "data"), "translations");
        var result = Array(translations).Select(item => String(item, "translatedText")).FirstOrDefault() ?? "";
        return NativeTextTask.Result(request.Model, Id, result, NativeMediaOptions.SafeResult(raw, key));
    }

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        yield return NativeTextTask.Completed(await CompleteChatAsync(request, headers, ct));
    }

    private static bool LanguageCode(string value) => value is { Length: > 0 and <= 32 }
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');
}
