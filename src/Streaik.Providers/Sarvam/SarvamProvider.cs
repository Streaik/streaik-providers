using System.Globalization;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class SarvamRegistration
{
    public static IServiceCollection AddSarvam(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SarvamProvider.Id, "https://api.sarvam.ai/");
        PublicMediaDelivery.AddClient(services, SarvamProvider.Storage);
        return services.AddProvider<SarvamProvider>(SarvamProvider.Id);
    }
}

internal sealed partial class SarvamProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id, "v2/"), INativeChatOptionsProvider, IChatAudioRoutingProvider
{
    internal const string Id = "sarvam", Storage = "sarvam-storage";
    private const string Mayura = "mayura:v1/translate-to/", Translate = "sarvam-translate:v1/translate/";
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "stream", "input", "text", "messages", "api-subscription-key", "job_id", "files" };
    private static readonly (string Code, string Name)[] MayuraLanguages =
        [("bn", "Bengali"), ("en", "English"), ("gu", "Gujarati"), ("hi", "Hindi"), ("kn", "Kannada"), ("ml", "Malayalam"),
         ("mr", "Marathi"), ("od", "Odia"), ("pa", "Punjabi"), ("ta", "Tamil"), ("te", "Telugu")];
    private static readonly (string Code, string Name)[] SarvamLanguages = [.. MayuraLanguages,
        ("as", "Assamese"), ("brx", "Bodo"), ("doi", "Dogri"), ("kok", "Konkani"), ("ks", "Kashmiri"), ("mai", "Maithili"),
        ("mni", "Manipuri"), ("ne", "Nepali"), ("sa", "Sanskrit"), ("sat", "Santali"), ("sd", "Sindhi"), ("ur", "Urdu")];
    private static readonly string[] SpeechModels = ["bulbul:v2", "bulbul:v3", "bulbul:v4-flash"];
    private static readonly string[] TranscriptionModels = ["saarika:v2.5", "saaras:v3", "saaras:v4"];

    protected override string ChatEndpointFor(string model) => model is "sarvam-105b" or "sarvam-105b-conversations" ? "v1/chat/completions" : base.ChatEndpointFor(model);
    protected override Action<HttpRequestHeaders> ChatAuth()
    {
        var key = ApiKey();
        return headers => { Auth(key)(headers); Bearer(key)(headers); };
    }
    private static Action<HttpRequestHeaders> Auth(string key) => headers => headers.Add("api-subscription-key", key);
    protected override Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct) => FetchRouterModelsAsync(ct);
    private async Task<JsonElement> FetchRouterModelsAsync(CancellationToken ct)
    {
        using var client = CreateClient();
        try { return await NativeHttp.GetAsync<JsonElement>(client, "v2/models", ChatAuth(), ct); }
        catch (HttpRequestException) { return default; } // The v2 router requires separate access on some accounts.
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var model in new[] { "sarvam-105b", "sarvam-105b-conversations" }.Select(id => Model(id, id, "language"))
            .Concat(SpeechModels.Select(id => Model(id, id, "speech")))
            .Concat(TranscriptionModels.Select(id => Model(id, id, "transcription"))))
        {
            seen.Add(model.Id);
            yield return model;
        }
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (!seen.Add(model.Id)) continue;
            model.Type = "language";
            yield return model;
        }
        foreach (var (target, name) in MayuraLanguages)
            yield return Model(Mayura + target + "-IN", "Mayura Translate to " + name, "language");
        foreach (var (source, sourceName) in SarvamLanguages)
            foreach (var (target, targetName) in SarvamLanguages)
                if (source != target) yield return Model(Translate + source + "-IN/to/" + target + "-IN", $"Sarvam Translate {sourceName} to {targetName}", "language");
    }

    public bool IsSpeechModel(string model) => SpeechModels.Contains(model, StringComparer.OrdinalIgnoreCase);
    public bool IsTranscriptionModel(string model) => TranscriptionModels.Contains(model, StringComparer.OrdinalIgnoreCase);
    private static Model Model(string id, string name, string type) => new() { Id = id, Name = name, Type = type, OwnedBy = "Sarvam" };
    private static bool IsTranslation(string model) => model.StartsWith(Mayura, StringComparison.OrdinalIgnoreCase) || model.StartsWith(Translate, StringComparison.OrdinalIgnoreCase);

    public override Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => IsTranslation(request.Model) ? TranslateAsync(request, headers, ct) : base.CompleteChatAsync(request, headers, ct);

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (IsTranslation(request.Model)) yield return NativeTextTask.Completed(await TranslateAsync(request, headers, ct));
        else await foreach (var part in base.StreamChatAsync(request, headers, ct)) yield return part;
    }

    private async Task<ChatCompletion> TranslateAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        NativeTextTask.Validate(request);
        var mayura = request.Model.StartsWith(Mayura, StringComparison.OrdinalIgnoreCase);
        var pair = mayura ? new[] { "auto", request.Model[Mayura.Length..] } : request.Model[Translate.Length..].Split("/to/");
        if (pair is not [var source, var target] || !pair.All(code => code.Length is > 1 and <= 24 && code.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')))
            throw new ProviderRequestException("Invalid Sarvam translation language selection.");
        var model = mayura ? "mayura:v1" : "sarvam-translate:v1";
        var payload = NativeMediaOptions.Read(Id, request.AdditionalProperties, Controls);
        NativeMediaOptions.Set(payload, "model", model);
        NativeMediaOptions.Set(payload, "source_language_code", source);
        NativeMediaOptions.Set(payload, "target_language_code", target);
        var messages = request.Messages.Where(message => message.Role == "user").Select(message => NativeTextTask.Text(message.Content)).Where(text => !string.IsNullOrWhiteSpace(text)).ToArray();
        if (messages.Length == 0) throw new ProviderRequestException("Sarvam translation requires user text.");
        var key = ApiKey();
        using var client = CreateClient();
        var translated = new List<string>();
        var raw = new List<JsonElement>();
        foreach (var message in messages)
        {
            var text = new System.Text.StringBuilder();
            foreach (var (chunk, separator) in Split(message, mayura ? 1000 : 2000))
            {
                NativeMediaOptions.Set(payload, "input", chunk);
                var result = await NativeHttp.PostAsync<object, JsonElement>(client, "translate", payload, Auth(key), headers, Json, ct);
                text.Append(String(result, "translated_text") ?? throw new JsonException("Sarvam returned no translation.")).Append(separator);
                raw.Add(NativeMediaOptions.SafeResult(result, key));
            }
            translated.Add(text.ToString());
        }
        return NativeTextTask.Result(request.Model, Id, string.Join('\n', translated), new { responses = raw });
    }

    private static IEnumerable<(string Text, string Separator)> Split(string text, int limit)
    {
        var starts = StringInfo.ParseCombiningCharacters(text);
        var start = 0;
        while (text.Length - start > limit)
        {
            var boundary = System.Array.BinarySearch(starts, start + limit);
            if (boundary < 0) boundary = ~boundary - 1;
            var end = starts[boundary];
            if (end <= start) throw new ProviderRequestException("Sarvam translation input contains an oversized text element.");
            var split = end;
            for (var i = boundary; i >= 0 && starts[i] > start + limit / 2; i--)
            {
                if (!char.IsWhiteSpace(text[starts[i]])) continue;
                split = starts[i];
                if (split > start && text[split - 1] is '.' or '!' or '?' or '।') break;
            }
            var next = split;
            while (next < text.Length && char.IsWhiteSpace(text[next])) next++;
            yield return (text[start..split], text[split..next]);
            start = next;
        }
        if (start < text.Length) yield return (text[start..], "");
    }
}
