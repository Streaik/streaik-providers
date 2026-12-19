using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Trelis;

public static class TrelisRegistration
{
    public static IServiceCollection AddTrelis(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, TrelisHttp.Id, "https://api.trelis.com/");
        services.AddHttpClient(TrelisHttp.Id, client => client.Timeout = TimeSpan.FromMinutes(5));
        services.AddScoped<TrelisHttp>();
        return services.AddProvider<TrelisProvider>(TrelisHttp.Id);
    }
}

internal sealed class TrelisProvider(IHttpClientFactory clients, IProviderCredentials credentials, TrelisHttp http)
    : CompatibleChatProvider(clients, credentials, TrelisHttp.Id, "v1/"), INativeChatOptionsProvider, INativeAudioSpeechProvider,
      IStreamingSpeechProvider, IRawAudioTranscriptionProvider, ITranscriptionProvider, IChatAudioRoutingProvider
{
    private const string Id = TrelisHttp.Id;
    private const string SpeechPath = "v1/audio/speech";
    private const string TranscriptionsPath = "v1/audio/transcriptions";
    private static readonly HashSet<string> AsrOptions = new(["model", "file", "upload_id", "stream"], StringComparer.OrdinalIgnoreCase);
    protected override bool AcceptChatOptionEnvelopes => true;

    public bool IsSpeechModel(string model) => model is "tts" or "tts-1" or "streaming-text-to-speech-en" or "streaming-text-to-speech-1-en"
        or "tts-egyptian" or "tts-egyptian-1" or "multilingual-eu-tts" or "text-to-speech" or "text-to-speech-1" or "streaming-tts-1-en"
        or "streaming-tts-en" or "tts-en" or "tts-en-1" or "egyptian-arabic-tts" or "text-to-speech-egyptian" or "text-to-speech-egyptian-1";

    public bool IsTranscriptionModel(string model) => model is "multispeaker-transcription" or "multispeaker-transcription-1" or "multispeaker"
        or "single-speaker-transcription" or "single-speaker-transcription-1" or "batch" or "trelis-asr-batch-v1"
        or "streaming-transcription" or "streaming-transcription-1" or "trelis-asr-turn-v1" or "trelis-stream-fast"
        or "tara" or "tara-1" or "hindi-transcription" or "hindi-transcription-1";

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        using var client = CreateClient();
        var models = await NativeHttp.GetAsync<JsonElement>(client, "v1/models", _ => { }, ct);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var card in Array(Property(models, "data")))
        {
            if (String(card, "id") is not { Length: > 0 } id) continue;
            var type = IsSpeechModel(id) ? "speech" : IsTranscriptionModel(id) ? "transcription"
                : id is "gemma-4-e4b-conversational" or "dark-arbor" ? "language" : null;
            if (type is null) continue; // Duplex and live diarization are WebSocket only; separation isn't transcription.
            var pinned = String(card, "latest_version");
            foreach (var model in new[] { id, pinned })
                if (!string.IsNullOrWhiteSpace(model) && ids.Add(model))
                    yield return new()
                    {
                        Id = model, Name = String(card, "name") ?? model, Type = type, OwnedBy = String(card, "owned_by") ?? Id,
                        Description = String(card, "description"), Created = ProviderModelJson.ReadCreated(card),
                        ContextWindow = ReadContextWindow(card), MaxTokens = ReadMaxTokens(card),
                        Pricing = type == "language" ? Property(card, "pricing") is { ValueKind: JsonValueKind.Object } price
                            ? price.Deserialize<ModelPricing>(ProviderModelJson.Options) : null : null
                    };
        }
    }

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => http.PostFormAsync(TranscriptionsPath, model, request, ct);

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = NativeMediaOptions.Read(Id, options, AsrOptions, legacyMetadata: true);
        if (language is { Length: > 0 } && !fields.ContainsKey("language")) NativeMediaOptions.Set(fields, "language", language);
        if (fields.TryGetValue("response_format", out var format) && format.ValueKind == JsonValueKind.String
            && format.GetString()!.Split(',').All(value => value.Trim() is not ("json" or "verbose_json" or "all" or "text")))
            throw new ProviderRequestException("Use native transcription for subtitle-only responses.", 422);
        using var form = HttpSpeechMedia.SdkForm(model, audio, mediaType, fileName, fields);
        using var response = await http.SendAsync(HttpMethod.Post, TranscriptionsPath, form, ct);
        if (response.Content.Headers.ContentType?.MediaType == "text/plain")
        {
            var text = await response.Content.ReadAsStringAsync(ct);
            return HttpSpeechMedia.Transcript(Id, JsonSerializer.SerializeToElement(text, Json), text, null, null, [], response);
        }
        var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        if (String(body, "job_id") is not { } jobId) return Transcript(body, response);

        // The SDK expects a finished transcript. Native HTTP instead returns the admission unchanged.
        using var deadline = Deadline(ct);
        var job = await WaitAsync(jobId, deadline.Token, ct);
        if (!Array(Property(job, "artifacts")).Any(artifact => String(artifact, "name") == "transcript.json"))
            throw new ProviderRequestException("Trelis produced no JSON transcript; use native transcription for subtitle-only responses.", 422);
        using var artifact = await http.DownloadArtifactAsync(jobId, "transcript.json", deadline.Token);
        return Transcript(await NativeHttp.ReadAsync<JsonElement>(artifact, Json, deadline.Token), artifact, job);
    }

    private static TranscriptionResponse Transcript(JsonElement body, HttpResponseMessage response, JsonElement? job = null)
    {
        var segments = HttpSpeechMedia.Segments(Property(body, "segments"), "start_s", "end_s").ToArray();
        if (segments.Length == 0) segments = HttpSpeechMedia.Segments(Property(body, "segments"), "start", "end").ToArray();
        if (segments.Length == 0) segments = HttpSpeechMedia.Segments(Property(body, "turns"), "start_s", "end_s").ToArray();
        return HttpSpeechMedia.Transcript(Id, body, String(body, "text") ?? throw new JsonException("Trelis returned no transcription text."),
            String(body, "language"), HttpSpeechMedia.Number(body, "duration_s") ?? HttpSpeechMedia.Number(job ?? default, "input_duration_s"),
            segments, response, job);
    }

    public Task<HttpResponseMessage> SpeakNativeAsync(string model, JsonElement request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = Copy(request)!.AsObject();
        body["model"] = model;
        return PostSpeechAsync(body, ct);
    }

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, streaming: true, ct);

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, streaming: false, ct);

    private async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, bool streaming, CancellationToken ct)
    {
        var payload = HttpSpeechMedia.SpeechPayload(Id, request);
        if (streaming && (payload["async_mode"] is JsonValue mode && mode.TryGetValue<bool>(out var asyncMode) && asyncMode
            || payload["webhook_url"] is JsonValue url && url.TryGetValue<string>(out var callback) && !string.IsNullOrWhiteSpace(callback)))
            throw new ProviderRequestException("Trelis batch jobs cannot return a speech stream.", 422);
        using var response = await PostSpeechAsync(payload, ct);
        if (response.StatusCode != HttpStatusCode.Accepted && response.Content.Headers.ContentType?.MediaType != "application/json")
            return HttpSpeechMedia.Speech(Id, response);
        if (streaming) throw new ProviderRequestException("Trelis returned a job instead of a speech stream.", 502);
        var admission = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var id = String(admission, "job_id") ?? throw new JsonException("Trelis returned no speech job ID.");
        using var deadline = Deadline(ct);
        var job = await WaitAsync(id, deadline.Token, ct);
        var audio = Array(Property(job, "artifacts"))
            .Where(item => String(item, "content_type") is { } type && (type.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)
                || type == "application/octet-stream" && String(item, "name")?.EndsWith(".pcm", StringComparison.OrdinalIgnoreCase) == true))
            .Select(item => String(item, "name")).Where(name => !string.IsNullOrWhiteSpace(name)).ToArray();
        if (audio.Length != 1) throw new JsonException("Expected exactly one Trelis speech artifact.");
        using var artifact = await http.DownloadArtifactAsync(id, audio[0]!, deadline.Token);
        return HttpSpeechMedia.Speech(Id, artifact, job);
    }

    private async Task<HttpResponseMessage> PostSpeechAsync(JsonObject body, CancellationToken ct)
    {
        using var content = JsonContent.Create(body, options: Json);
        return await http.SendAsync(HttpMethod.Post, SpeechPath, content, ct);
    }

    private static CancellationTokenSource Deadline(CancellationToken ct)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        return deadline;
    }

    private async Task<JsonElement> WaitAsync(string id, CancellationToken deadline, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                var job = await http.GetJobAsync(id, deadline);
                switch (String(job, "status"))
                {
                    case "completed": return job;
                    case "queued" or "running": await Task.Delay(TimeSpan.FromSeconds(2), deadline); break;
                    case "failed": throw new ProviderRequestException("The Trelis job failed.", 502);
                    case "expired": throw new ProviderRequestException("The Trelis job expired.", 410);
                    default: throw new JsonException("Unrecognized Trelis job status.");
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new ProviderRequestException("The Trelis job exceeded the wait limit. Use native HTTP for long-running jobs.", 504);
        }
    }
}
