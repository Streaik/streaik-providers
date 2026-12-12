using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.PaxaLabs;

public static class PaxaLabsProviderRegistration
{
    public static IServiceCollection AddPaxaLabs(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, PaxaLabsProvider.Id, "https://api.paxalabs.com/v1/");
        return services.AddProvider<PaxaLabsProvider>(PaxaLabsProvider.Id);
    }
}

internal sealed class PaxaLabsProvider(IHttpClientFactory clients, IProviderCredentials credentials) : IModelListingProvider,
    IChatCompletionsProvider, INativeChatOptionsProvider, IStreamingSpeechProvider, IChatAudioRoutingProvider
{
    internal const string Id = "paxalabs";
    private const string Speech = "paxa-tts-flash-v1", Translation = "paxa-translation-lite-v1", Ocr = "paxa-ocr-lite-v1";
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "stream", "stream_format", "instructions" };

    internal static bool IsOcr(string model) => model == Ocr;
    internal static bool IsTranslation(string model) => model == Translation;
    public bool IsSpeechModel(string model) => model == Speech || model.StartsWith(Speech + "/", StringComparison.Ordinal);
    public bool IsTranscriptionModel(string model) => false;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        // Paxa publishes this catalog without authentication.
        var raw = await NativeHttp.GetAsync<JsonElement>(client, "models", static _ => { }, ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in Array(Property(raw, "models")))
        {
            if (String(item, "id") is not { Length: > 0 } id || !seen.Add(id)) continue;
            var name = String(item, "name") ?? id;
            var product = String(item, "product");
            yield return new() { Id = id, Name = name, OwnedBy = Id, Description = String(item, "description"),
                Type = product switch { "tts" => "speech", "translation" or "ocr" => "language", _ => product ?? "model" } };
            if (product != "tts") continue;
            foreach (var voice in Array(Property(item, "voices")))
                if (voice.ValueKind == JsonValueKind.String && voice.GetString() is { Length: > 0 } voiceId && seen.Add($"{id}/{voiceId}"))
                    yield return new() { Id = $"{id}/{voiceId}", Name = $"{name} / {voiceId}", OwnedBy = Id, Type = "speech", Tags = ["voice"] };
        }
    }

    public async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        NativeTextTask.Validate(request);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var fields = NativeDocumentChat.Options(request, Id, ["text", "document"]);
        if (IsTranslation(request.Model))
        {
            var content = NativeDocumentChat.LatestUser(request);
            var texts = (content.Text is { } text ? [text] : (content.Parts ?? []).Select(part => part is ChatMessageTextPart block
                ? block.Text : throw new ProviderRequestException("Paxa Labs translation accepts only text.", 422)).ToArray())
                .Where(text => !string.IsNullOrWhiteSpace(text)).ToArray();
            if (texts.Length == 0) throw new ProviderRequestException("Paxa Labs translation requires text in the latest user message.", 422);
            Set(fields, "text", texts.Length == 1 ? (object)texts[0] : texts);
            Set(fields, "model", Translation);
            fields.TryAdd("source", JsonSerializer.SerializeToElement("auto"));
            fields.TryAdd("target", JsonSerializer.SerializeToElement("th"));
            var instructions = request.Messages.Where(message => message.Role is "system" or "developer").Select(message => NativeTextTask.Text(message.Content)).ToArray();
            if (instructions.Length > 0) fields.TryAdd("instructions", JsonSerializer.SerializeToElement(string.Join('\n', instructions)));
            var raw = await NativeHttp.PostAsync<object, JsonElement>(client, "translate", fields, NativeHttp.Bearer(key), headers, Json, ct);
            var translations = Array(Property(raw, "translations")).Select(item => String(item, "text") ?? throw new JsonException("Missing Paxa translation text.")).ToArray();
            if (translations.Length != texts.Length) throw new JsonException("Paxa Labs returned an incomplete translation batch.");
            return NativeTextTask.Result(request.Model, Id, string.Join('\n', translations), SafeResult(raw, key));
        }

        if (!IsOcr(request.Model)) throw new ProviderRequestException("Select a Paxa Labs translation or OCR model.", 422);
        var format = fields.TryGetValue("output", out var option) ? (option.ValueKind == JsonValueKind.String ? option.GetString() : null) : "markdown";
        if (format is not ("markdown" or "structured")) throw new ProviderRequestException("Paxa Labs OCR output must be markdown or structured.");
        Set(fields, "model", Ocr);
        Set(fields, "output", format);
        var responses = new List<object>();
        var pages = new List<string>();
        foreach (var file in NativeDocumentChat.Read(request, allowUrl: false))
        {
            Set(fields, "document", file.Base64);
            var raw = await NativeHttp.PostAsync<object, JsonElement>(client, "ocr", fields, NativeHttp.Bearer(key), headers, Json, ct);
            var safe = SafeResult(raw, key);
            responses.Add(new { file.Filename, response = safe });
            pages.AddRange(Array(Property(safe, "pages")).Select(page => format == "markdown" ? String(page, "markdown") ?? page.GetRawText() : page.GetRawText()));
        }
        return NativeTextTask.Result(request.Model, Id, string.Join("\n\n", pages), new { output = format, files = responses });
    }

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        yield return NativeTextTask.Completed(await CompleteChatAsync(request, headers, ct));
    }

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeechAsync(request, headers, false, ct);

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeechAsync(request, headers, true, ct);

    private async Task<HttpResponseMessage> SpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers,
        bool stream, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("Select a Paxa Labs speech model.", 422);
        var fields = Read(Id, request.AdditionalProperties, SpeechControls);
        var voice = string.IsNullOrWhiteSpace(request.Voice) ? (request.Model.Length > Speech.Length ? request.Model[(Speech.Length + 1)..] : Option("voice")) : request.Voice;
        if (string.IsNullOrWhiteSpace(voice)) throw new ProviderRequestException("A Paxa Labs voice is required.");
        var specifiedFormat = request.ResponseFormat ?? Option("response_format");
        var format = string.IsNullOrWhiteSpace(specifiedFormat) ? "mp3" : specifiedFormat.Trim().ToLowerInvariant();
        var mime = format switch { "mp3" => "audio/mpeg", "wav" => "audio/wav", "opus" => "audio/ogg",
            _ => throw new ProviderRequestException("Paxa Labs supports mp3, opus, and wav.") };
        Set(fields, "model", Speech);
        Set(fields, "input", request.Input);
        Set(fields, "voice", voice);
        Set(fields, "response_format", format);
        Set(fields, "stream", stream);
        if (request.Speed is { } speed) Set(fields, "speed", speed);

        using var client = clients.CreateClient(Id);
        using var response = await SendAsync(client, HttpMethod.Post, "audio/speech", JsonContent.Create(fields, options: Json), "Bearer", RequiredKey(credentials, Id), headers, ct);
        var audio = response.Content;
        if (audio.Headers.ContentType?.MediaType is null or "application/octet-stream") audio.Headers.ContentType = new MediaTypeHeaderValue(mime);
        var metadata = Metadata(Id, new { model = Speech, voice, headers = NativeHttp.SafeResponseMetadataHeaders(response) });
        response.Content = null;
        return new SpeechProviderResponse(audio, metadata);

        string? Option(string name) => fields.GetValueOrDefault(name) switch
        {
            { ValueKind: JsonValueKind.String } value => value.GetString(),
            { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => null,
            _ => throw new ProviderRequestException($"Paxa Labs {name} must be a string.")
        };
    }
}
