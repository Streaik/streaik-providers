using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class ASRGERegistration
{
    public static IServiceCollection AddASRGE(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ASRGEProvider.Id, "https://asr.ge/api/audio/");
        return services.AddProvider<ASRGEProvider>(ASRGEProvider.Id);
    }
}

internal sealed class ASRGEProvider(IHttpClientFactory clients, IProviderCredentials credentials, TimeProvider? time = null)
    : IModelListingProvider, ITranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "asrge";
    private readonly TimeProvider clock = time ?? TimeProvider.System;
    internal Action<JsonElement>? TerminalUsageObserver { get; set; }
    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct) => StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct);
    public bool IsSpeechModel(string model) => false;
    public bool IsTranscriptionModel(string model) => model == "transcribe";

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Unknown ASR.GE model.");
        var fields = NativeMediaOptions.Read(Id, options, new HashSet<string>(), legacyMetadata: true);
        if (string.IsNullOrWhiteSpace(language)) language = fields.TryGetValue("language", out var lang) ? lang.ToString() : null;
        var correction = fields.TryGetValue("correction", out var mode) ? mode.ToString() : null;
        if (language is not (null or "ka" or "en" or "ru")) throw new ProviderRequestException("ASR.GE language must be ka, en or ru.");
        if (correction is not (null or "grammar" or "spoken" or "none")) throw new ProviderRequestException("Invalid ASR.GE correction.");
        var extension = mediaType.Split(';')[0].Trim().ToLowerInvariant() switch
        {
            "audio/wav" or "audio/x-wav" or "audio/wave" => "wav", "audio/mpeg" or "audio/mp3" => "mp3",
            "audio/ogg" => "ogg", "audio/flac" or "audio/x-flac" => "flac", "audio/webm" => "webm",
            "audio/mp4" or "audio/m4a" or "audio/x-m4a" => "m4a",
            "" or "application/octet-stream" when Path.GetExtension(fileName).ToLowerInvariant() is ".wav" or ".mp3" or ".ogg" or ".flac" or ".m4a" or ".webm"
                => Path.GetExtension(fileName)[1..].ToLowerInvariant(),
            _ => throw new ProviderRequestException("Unsupported ASR.GE audio format.", 415)
        };
        var token = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        NativeHttp.Bearer(token)(client.DefaultRequestHeaders);
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        if (audio.CanSeek && audio.Length == audio.Position) throw new ProviderRequestException("ASR.GE requires nonempty audio.");
        var bytes = await BoundedBytesAsync(audio, 7 * 1024 * 1024, ct);
        using var form = new MultipartFormDataContent();
        AddFile(form, "media", new MemoryStream(bytes.Array!, bytes.Offset, bytes.Count, false), mediaType,
            Path.ChangeExtension(string.IsNullOrWhiteSpace(fileName) ? "audio" : fileName, extension));
        if (language != null) form.Add(new StringContent(language), "language");
        if (correction != null) form.Add(new StringContent(correction), "correction");
        using var submit = new HttpRequestMessage(HttpMethod.Post, "process") { Content = form };
        using var accepted = await NativeHttp.SendAsync(client, submit, ct);
        var job = await NativeHttp.ReadAsync<JsonElement>(accepted, Json, ct);
        var id = MediaJob.JobId(job);
        // Never follow result_url with the user's token. A new submission is a separate charge.
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(8), clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        try
        {
            var delay = MediaJob.PollSeconds(accepted, 0);
            for (var poll = 0; poll < 32; poll++)
            {
                if (delay > 0) await Task.Delay(TimeSpan.FromSeconds(delay), clock, linked.Token);
                using var request = new HttpRequestMessage(HttpMethod.Get, $"process/{id}?segments=1");
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
                delay = MediaJob.PollSeconds(response, 15);
                if (response.StatusCode == HttpStatusCode.TooManyRequests && response.Headers.RetryAfter != null) continue;
                await NativeHttp.EnsureSuccessAsync(response, request, client.DefaultRequestHeaders, linked.Token);
                var body = NativeMediaOptions.SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, linked.Token), token);
                if (String(body, "id") is { } returned && returned != id) throw new JsonException("ASR.GE job ID changed.");
                var status = String(body, "status") ?? throw new JsonException("Missing ASR.GE job status.");
                if (status is not ("done" or "failed" or "rejected")) continue;
                var usage = JsonSerializer.SerializeToElement(body.EnumerateObject()
                    .Where(p => p.Name is "duration_s" or "cost_gel" or "currency" or "correction" or "status" or "usage")
                    .ToDictionary(p => p.Name, p => p.Value));
                TerminalUsageObserver?.Invoke(usage);
                if (status != "done")
                {
                    var error = new UpstreamHttpException(status == "rejected" ? HttpStatusCode.UnprocessableEntity : HttpStatusCode.BadGateway,
                        $"ASR.GE job {status}: {String(body, "error") ?? status}") { NativeCode = status };
                    error.Data[Id] = body;
                    throw error;
                }
                return new()
                {
                    Text = String(body, "transcript") ?? throw new JsonException("Missing ASR.GE transcript."),
                    Language = String(body, "language"), DurationInSeconds = HttpFileTranscription.Number(body, "duration_s"),
                    // Segment offsets belong to raw_transcript, never re-slice the corrected text.
                    Segments = HttpFileTranscription.Timings(body, "segments", "text").ToArray(), Usage = usage,
                    ProviderMetadata = NativeMediaOptions.Metadata(Id, body),
                    Response = new() { ModelId = model, Body = body, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(response) }
                };
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested) { }
        throw new ProviderRequestException("ASR.GE job timed out.", 504);
    }
}
