using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

// Single-turn native tasks use the same chat and audio bridges as compatible providers,
// without advertising an embeddings endpoint or sending chat controls to a task API.
internal abstract class TranslationSpeechProvider(IHttpClientFactory clients, IProviderCredentials credentials,
    string id, string speech, string transcription, string[] voices, bool sendLanguage)
    : CompatibleChatProvider(clients, credentials, id), INativeChatOptionsProvider, IChatAudioRoutingProvider,
      IStreamingSpeechProvider, ITranscriptionProvider, INativeAudioTranscriptionProvider
{
    private readonly CompatibleTranscriptionEndpoints transcripts = new(clients, credentials, id,
        path: "audio/transcriptions", includeResponseMetadata: true, batchResponseFormat: null,
        sanitizeResponseMetadata: true, legacyMetadata: true, prepareFields: fields =>
        {
            foreach (var name in fields.Keys.ToArray())
                if (!sendLanguage || name != "language") fields.Remove(name);
        });

    public bool UsesScopedChatOptions => true;
    protected override bool AcceptChatOptionEnvelopes => true;
    public bool IsSpeechModel(string model) => model.Equals(speech, StringComparison.OrdinalIgnoreCase) || Voice(model) != null;
    public bool IsTranscriptionModel(string model) => model.Equals(transcription, StringComparison.OrdinalIgnoreCase);
    private string? Voice(string model) => model.StartsWith(speech + "/", StringComparison.OrdinalIgnoreCase)
        ? voices.FirstOrDefault(v => v == model[(speech.Length + 1)..]) : null;
    protected IEnumerable<Model> Voices(string? parent = null) => voices.Select(v => new Model
        { Id = $"{parent ?? speech}/{v}", Name = v, OwnedBy = ProviderId, Type = "speech", Tags = ["voice"] });

    protected static Dictionary<string, JsonElement> Options(string provider, IReadOnlyDictionary<string, JsonElement>? options, params string[] names)
        => Read(provider, options, new HashSet<string>(), legacyMetadata: true).Where(p => names.Contains(p.Key)).ToDictionary();

    protected abstract object SpeechBody(AudioSpeechRequest request, string? voice);
    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model) || string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("Select a speech model and provide text.");
        if (request.ResponseFormat is not (null or "wav")) throw new ProviderRequestException("Only WAV speech is available.", 422);
        var voice = Voice(request.Model) ?? request.Voice ?? StringOption(Options(ProviderId, request.AdditionalProperties, "voice"), "voice");
        var body = SpeechBody(request, voice);
        using var client = CreateClient();
        using var message = NativeHttp.Post("audio/speech", body, Bearer(ApiKey()), headers, Json, "audio/wav");
        using var response = await NativeHttp.SendAsync(client, message, ct);
        return SpeechProviderResponse.TakeAudio(response, body, Metadata(ProviderId, NativeHttp.SafeResponseMetadataHeaders(response)));
    }

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => IsTranscriptionModel(model) ? transcripts.TranscribeAsync(model, audio, mediaType, fileName, sendLanguage ? language : null, options, headers, ct)
            : throw new ProviderRequestException("Select a transcription model.");

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => IsTranscriptionModel(model) && request.Files.Count == 1 && request.Files.GetFile("file") is { Length: > 0 }
            ? transcripts.NativeAsync(model, request, headers, ct, emulateStreaming: true)
            : throw new ProviderRequestException("Select a transcription model and one recording.");

    protected abstract bool IsTask(ChatCompletionOptions request);
    protected abstract Task<ChatCompletion> RunAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct);

    public override Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTask(request)) return base.CompleteChatAsync(request, headers, ct);
        NativeTextTask.Validate(request);
        return RunAsync(request, headers, ct);
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (IsTask(request)) yield return NativeTextTask.Completed(await CompleteChatAsync(request, headers, ct));
        else await foreach (var update in base.StreamChatAsync(request, headers, ct)) yield return update;
    }

    protected static (string Url, string Mime, byte[] Bytes) Page(ChatCompletionOptions request, bool pdf)
    {
        var files = request.Messages.LastOrDefault(m => m.Role == "user")?.Content.Parts?.Where(p => p is not ChatMessageTextPart).ToArray();
        var url = files switch
        {
            [ChatMessageImagePart image] => image.ImageUrl.Url,
            [ChatMessageFilePart file] => file.File.FileData,
            _ => null
        };
        if (url == null || !url.StartsWith("data:", StringComparison.Ordinal) || url.IndexOf(";base64,", StringComparison.Ordinal) is not (> 5 and < 40))
            throw new ProviderRequestException("OCR requires one inline page.");
        var mime = url[5..url.IndexOf(';')];
        if (mime is not ("image/png" or "image/jpeg") && !(pdf && mime is "image/webp" or "image/tiff" or "application/pdf"))
            throw new ProviderRequestException("Unsupported OCR page type.", 415);
        byte[] bytes;
        try { bytes = Convert.FromBase64String(url[(url.IndexOf(',') + 1)..]); }
        catch (FormatException) { throw new ProviderRequestException("Invalid page data."); }
        if (bytes.Length == 0 || pdf && bytes.Length > 20 * 1024 * 1024) throw new ProviderRequestException("Invalid page size.");
        return (url, mime, bytes);
    }
}
