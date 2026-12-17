using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.LelapaAI;

public static class LelapaAIRegistration
{
    public static IServiceCollection AddLelapaAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, LelapaAIProvider.Id, "https://api.lelapa.ai/v1/");
        return services.AddProvider<LelapaAIProvider>(LelapaAIProvider.Id);
    }
}

internal sealed class LelapaAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IChatCompletionsProvider, INativeChatOptionsProvider, IModelListingProvider, ITranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "lelapaai";
    private const string TranslateModel = "vulavula", TranscribeModel = "vulavula-transcribe";
    private const string Source = "source_lang", Target = "target_lang";
    private static readonly string[] Languages = ["eng_Latn", "zul_Latn", "xho_Latn", "afr_Latn", "nso_Latn", "sot_Latn", "ssw_Latn", "tso_Latn", "tsn_Latn", "swh_Latn"];
    private static readonly HashSet<string> TranscriptionLanguages = new(["afr", "zul", "sot", "eng", "fra", "cs-zul"], StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> TranslationReserved = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "messages", "stream", "store", "background", "input_text", "tools", "tool_choice", "response_format", "x-client-token" };
    private static readonly HashSet<string> TranscriptionReserved = new(StringComparer.OrdinalIgnoreCase)
        { "model", "file", "audio", "stream", "response_format", "language", "x-client-token" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var key = credentials.GetApiKey(Id);
        if (string.IsNullOrWhiteSpace(key)) yield break;
        await foreach (var model in StaticModelListing.ListAsync(Id, key, ct)) yield return model;
        foreach (var source in Languages)
            foreach (var target in Languages)
                if (source != target)
                {
                    ct.ThrowIfCancellationRequested();
                    yield return new Model { Id = $"{TranslateModel}/{source}/{target}", Name = $"VulaVula Translate {source} to {target}",
                        OwnedBy = Id, Type = "language", Tags = ["translate", source[..3], target[..3]] };
                }
    }

    public bool IsSpeechModel(string model) => false;
    public bool IsTranscriptionModel(string model) => model == TranscribeModel;

    public async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        NativeTextTask.Validate(request);
        if (request.Messages.Any(message => message.ToolCalls?.Any() == true || message.ToolCallId is not null)
            || request.ToolChoiceOption is ChatCompletionNamedToolChoice || request.ToolChoice is not (null or "none"))
            throw new ProviderRequestException("VulaVula translation does not support tools.", 422);

        var payload = NativeMediaOptions.Read(Id, request.AdditionalProperties, TranslationReserved);
        var path = request.Model.Split('/');
        if (!path[0].Equals(TranslateModel, StringComparison.OrdinalIgnoreCase) || path.Length is not (1 or 3))
            throw new ProviderRequestException("Use vulavula with source_lang and target_lang, or vulavula/<source_lang>/<target_lang>.");
        var source = TranslationLanguage(path.Length == 3 ? path[1] : OptionText(payload, Source), Source);
        var target = TranslationLanguage(path.Length == 3 ? path[2] : OptionText(payload, Target), Target);
        if (source == target) throw new ProviderRequestException("VulaVula source and target languages must differ.");
        NativeMediaOptions.Set(payload, Source, source);
        NativeMediaOptions.Set(payload, Target, target);

        var texts = request.Messages.Where(message => message.Role == "user").SelectMany(message => message.Content.Text is { } text
            ? [text] : (message.Content.Parts ?? []).Select(part => part is ChatMessageTextPart value ? value.Text
                : throw new ProviderRequestException("VulaVula translation accepts text only.", 422)))
            .Where(text => !string.IsNullOrWhiteSpace(text)).ToArray();
        if (texts.Length == 0) throw new ProviderRequestException("VulaVula translation requires user text.");

        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var translations = new List<string>(texts.Length);
        var responses = new List<JsonElement>(texts.Length);
        foreach (var text in texts)
        {
            NativeMediaOptions.Set(payload, "input_text", text);
            var result = await NativeHttp.PostAsync<object, JsonElement>(client, "translate/process", payload, Auth(key), headers, Json, ct);
            translations.Add(Array(Property(result, "translation")).Select(item => String(item, "translated_text")).FirstOrDefault(item => item is not null)
                ?? throw new JsonException("VulaVula did not return translated text."));
            responses.Add(NativeMediaOptions.SafeResult(result, key));
        }

        return NativeTextTask.Result(request.Model, Id, string.Join('\n', translations), new Dictionary<string, object>
        {
            [Source] = source, [Target] = target, ["responses"] = responses
        });
    }

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        // The provider is synchronous; emit the completed translation through the existing chat bridge.
        yield return NativeTextTask.Completed(await CompleteChatAsync(request, headers, ct));
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (model is not (TranslateModel or TranscribeModel)) throw new ProviderRequestException("Select the VulaVula transcription model.");
        var fields = NativeMediaOptions.Read(Id, options, TranscriptionReserved);
        var lang = OptionText(fields, "lang_code") ?? language;
        if (!string.IsNullOrWhiteSpace(lang))
        {
            if (!TranscriptionLanguages.Contains(lang)) throw new ProviderRequestException("Unsupported VulaVula transcription language.");
            NativeMediaOptions.Set(fields, "lang_code", lang.ToLowerInvariant());
        }
        if (fields.Remove("diarize", out var alias)) fields.TryAdd("diarise", alias);
        foreach (var flag in new[] { "diarise", "detect_music" })
            if (fields.TryGetValue(flag, out var value) && value.ValueKind != JsonValueKind.Null)
            {
                fields[flag] = JsonSerializer.SerializeToElement(QueryValue(value).ToLowerInvariant() switch
                {
                    "true" or "1" => 1, "false" or "0" => 0,
                    _ => throw new ProviderRequestException($"VulaVula {flag} expects a boolean or 0/1.")
                });
            }
        var query = string.Join('&', fields.Where(field => field.Value.ValueKind != JsonValueKind.Null)
            .Select(field => $"{Uri.EscapeDataString(field.Key)}={Uri.EscapeDataString(QueryValue(field.Value))}"));

        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var form = new MultipartFormDataContent();
        var file = new StreamContent(audio);
        form.Add(file, "file", string.IsNullOrWhiteSpace(fileName) ? "audio" : fileName);
        file.Headers.ContentType = MediaTypeHeaderValue.TryParse(mediaType, out var type) ? type : new("application/octet-stream");
        using var request = new HttpRequestMessage(HttpMethod.Post, "transcribe/sync" + (query.Length == 0 ? "" : "?" + query)) { Content = form };
        Auth(key)(request.Headers);
        NativeHttp.ApplyHeaders(request, headers);
        using var response = await NativeHttp.SendAsync(client, request, ct);
        var raw = NativeMediaOptions.SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key);
        var warnings = Property(raw, "warnings");
        return new TranscriptionResponse
        {
            Text = String(raw, "transcription_text") ?? throw new JsonException("VulaVula did not return transcription text."),
            Language = String(raw, "language_code"), DurationInSeconds = Number(raw, "audio_length_seconds"),
            Segments = Array(Property(Property(raw, "diarisation_result"), "timeline"))
                .Where(segment => !string.IsNullOrWhiteSpace(String(segment, "text")))
                .Select(segment => new TranscriptionSegment { Text = String(segment, "text")!,
                    StartSecond = Number(segment, "start_time") ?? 0, EndSecond = Number(segment, "end_time") ?? 0 }).ToArray(),
            Warnings = warnings.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? [] : [warnings],
            ProviderMetadata = new() { [Id] = raw },
            Response = new() { ModelId = model, Body = raw, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(response) }
        };
    }

    private static Action<HttpRequestHeaders> Auth(string key) => headers => headers.Add("X-CLIENT-TOKEN", key);

    private static string TranslationLanguage(string? value, string name)
        => Languages.FirstOrDefault(code => code.Equals(value, StringComparison.OrdinalIgnoreCase))
            ?? throw new ProviderRequestException($"VulaVula requires a supported {name} code.");

    private static string? OptionText(Dictionary<string, JsonElement> fields, string name)
        => fields.TryGetValue(name, out var value) ? value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(), JsonValueKind.Null => null,
            _ => throw new ProviderRequestException($"VulaVula {name} must be a string.")
        } : null;

    private static string QueryValue(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();

    private static double? Number(JsonElement root, string name)
        => Property(root, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out var number) ? number : null;
}
