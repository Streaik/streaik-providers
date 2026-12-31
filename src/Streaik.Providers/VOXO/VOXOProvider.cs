using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class VOXORegistration
{
    public static IServiceCollection AddVOXO(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, VOXOProvider.Id, (_, client) =>
        {
            client.BaseAddress = new("https://api.voxo.now/");
            client.Timeout = TimeSpan.FromMinutes(6);
        });
        PublicMediaDelivery.AddClient(services, VOXOProvider.Assets);
        return services.AddProvider<VOXOProvider>(VOXOProvider.Id, "Idempotency-Key");
    }
}

internal sealed class VOXOProvider(IHttpClientFactory clients, IProviderCredentials credentials, TimeProvider? clock = null)
    : IModelListingProvider, IChatAudioRoutingProvider, IStreamingSpeechProvider, ITranscriptionProvider, INativeAudioTranscriptionProvider
{
    internal const string Id = "voxo", Assets = "voxo-assets";
    private const string Speech = "higgs-tts-3-4b", Transcription = "whisper-large-v3";
    private readonly CompatibleTranscriptionEndpoints transcripts = new(clients, credentials, Id, includeResponseMetadata: true,
        sanitizeResponseMetadata: true, acceptPlainText: true, acceptSubtitles: true, legacyMetadata: true, extendedAudioFormats: true);

    public bool IsSpeechModel(string model) => model == Speech;
    public bool IsTranscriptionModel(string model) => model == Transcription;
    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { Length: > 0 } key) yield break;
        await foreach (var model in StaticModelListing.ListAsync(Id, key, ct))
            if (model.Id is Speech or Transcription) yield return model;
    }

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => IsTranscriptionModel(model) ? transcripts.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct)
            : throw new ProviderRequestException("Select a VOXO transcription model.");

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => IsTranscriptionModel(model) && request.Files.Count == 1 && request.Files.GetFile("file") is { Length: > 0 } && request["stream"] != "true"
            ? transcripts.NativeAsync(model, request, headers, ct)
            : throw new ProviderRequestException("Select VOXO transcription and one non-streamed recording.", 422);

    // The compatible endpoint chooses progressive delivery for long MP3/Opus requests itself.
    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    internal static void AddDialogueTurns(StreamingSpeechRequest request, Dictionary<string, JsonElement> options)
    {
        if (options.ContainsKey("turns")) throw new ProviderRequestException("Provide VOXO turns or speech parts, not both.");
        Set(options, "turns", request.Text.Select(part =>
        {
            var turn = ReadScoped(Id, part.ProviderOptions, new HashSet<string> { "text" });
            Set(turn, "text", part.Text);
            if (part.Voice is { } voice) Set(turn, "voice_id", voice);
            else if (!turn.ContainsKey("voice_id") && request.Voice is { } fallback) Set(turn, "voice_id", fallback);
            return turn;
        }));
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("Select a VOXO speech model.");
        var options = Read(Id, request.AdditionalProperties, new HashSet<string>(), true);
        var task = StringOption(options, "task_type");
        if (task is not (null or "tts" or "tts_dialogue") || options.Keys.Any(k => k.StartsWith("reference_audio", StringComparison.OrdinalIgnoreCase)))
            throw new ProviderRequestException("Only VOXO synthesis and dialogue are supported.", 422);
        var dialogue = options.TryGetValue("turns", out var turns);
        if (task == "tts_dialogue" && !dialogue || task == "tts" && dialogue)
            throw new ProviderRequestException("VOXO dialogue requires turns.", 422);
        if (!dialogue && (string.IsNullOrWhiteSpace(request.Input) || request.Input.EnumerateRunes().Count() > 5000))
            throw new ProviderRequestException("Provide 1–5000 characters of VOXO text.", 422);
        var voice = request.Voice ?? StringOption(options, "voice") ?? StringOption(options, "voice_id");
        var format = request.ResponseFormat ?? StringOption(options, "response_format");
        var native = task != null || dialogue || options.Keys.Any(k => k is "language" or "controls" or "seed" or "temperature" or "top_k" or "voice_id");
        using var client = clients.CreateClient(Id);
        var key = RequiredKey(credentials, Id);
        if (!native)
        {
            if (format is not (null or "mp3" or "opus" or "flac" or "wav" or "aac" or "pcm"))
                throw new ProviderRequestException("Unsupported VOXO audio format.", 422);
            var body = new { input = request.Input, voice, response_format = format, speed = request.Speed };
            using var post = NativeHttp.Post("v1/audio/speech", body, NativeHttp.Bearer(key), headers, Json, "audio/*");
            return await NativeHttp.SendAsync(client, post, ct);
        }
        if (format is not (null or "wav") || request.Speed != null)
            throw new ProviderRequestException("VOXO native synthesis returns WAV; use prosody for pace.", 422);
        var job = options.Where(p => p.Key is "language" or "seed" or "temperature" or "top_k").ToDictionary();
        Set(job, "task_type", dialogue ? "tts_dialogue" : "tts");
        if (dialogue)
        {
            if (turns.ValueKind != JsonValueKind.Array || turns.GetArrayLength() is < 1 or > 40 ||
                turns.EnumerateArray().Any(t => string.IsNullOrWhiteSpace(String(t, "text")) ||
                    t.EnumerateObject().Any(p => p.Name is not ("text" or "voice_id" or "controls"))) ||
                turns.EnumerateArray().Sum(t => String(t, "text")!.EnumerateRunes().Count()) > 5000)
                throw new ProviderRequestException("Provide 1–40 VOXO turns with text and optional voice_id and controls (5000 characters total).", 422);
            job["turns"] = turns;
        }
        else
        {
            Set(job, "text", request.Input);
            if (voice != null) Set(job, "voice_id", voice);
            if (options.TryGetValue("controls", out var controls)) job["controls"] = controls;
        }
        var created = await NativeHttp.PostAsync<object, JsonElement>(client, "v1/generations", job, NativeHttp.Bearer(key), headers, Json, ct);
        var path = "v1/generations/" + MediaJob.JobId(created);
        var result = await MediaJobs.PollAsync(created, state => String(state, "status") switch
        {
            null when state.Equals(created) => 2, // An acknowledgement may contain just the job ID.
            "queued" or "generating" => 2,
            "succeeded" => null,
            "cancelled" or "failed" => throw new ProviderRequestException("VOXO generation failed or was cancelled.", 502),
            _ => throw new JsonException("Unexpected VOXO job status.")
        }, (_, token) => NativeHttp.GetAsync<JsonElement>(client, path, NativeHttp.Bearer(key), token), clock ?? TimeProvider.System, ct);
        var url = String(Array(Property(result, "outputs")).FirstOrDefault(), "download_url") ?? throw new JsonException("Missing VOXO output.");
        using var assets = clients.CreateClient(Assets);
        var (bytes, mime) = await PublicMediaDelivery.DownloadBytesAsync(assets, url, "audio/wav", 50_000_000, ct);
        if (bytes.Count == 0) throw new IOException("Empty VOXO output.");
        var content = new ByteArrayContent(bytes.Array!, bytes.Offset, bytes.Count);
        content.Headers.ContentType = new(mime);
        var safe = SafeResult(result, key, url);
        return new SpeechProviderResponse(content, Metadata(Id, safe)) { Usage = NativeUsage(safe), RequestBody = job, ResponseBody = safe };
    }
}
