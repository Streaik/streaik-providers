using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class MeetWaveRegistration
{
    public static IServiceCollection AddMeetWave(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, MeetWaveProvider.Id, "https://api.meetwave.io/v1/");
        return services.AddProvider<MeetWaveProvider>(MeetWaveProvider.Id, "Idempotency-Key");
    }
}

internal sealed class MeetWaveProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IChatAudioRoutingProvider, ITranscriptionProvider, IStreamingTranscriptionProvider, IRealtimeTokenProvider
{
    internal const string Id = "meetwave";
    private static readonly string[] Languages = ["en", "es", "pt", "ru", "de", "fr", "it"];
    private static bool Live(string model) => model == "realtime" || Languages.Any(code => model == "realtime/" + code);
    public bool IsSpeechModel(string model) => false;
    public bool IsTranscriptionModel(string model) => model == "batch";

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id))) yield break;
        yield return new() { Id = "batch", Name = "MeetWave Batch", OwnedBy = Id, Type = "transcription" };
        yield return new() { Id = "realtime", Name = "MeetWave Stream", OwnedBy = Id, Type = "transcription", Tags = ["realtime"] };
        foreach (var code in Languages)
            yield return new() { Id = "realtime/" + code, Name = "MeetWave Live · " + code, OwnedBy = Id, Type = "transcription", Tags = ["realtime"] };
        await Task.CompletedTask;
    }

    public async Task<RealtimeTokenResponse> CreateRealtimeTokenAsync(string model, RealtimeTokenRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        RealtimeOptions.ValidateNativeConfig(request.SessionConfig);
        if (!Live(model) || RealtimeOptions.Read(request, Id).Count != 0)
            throw new ProviderRequestException("Select a MeetWave stream and send options on the socket.");
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var body = await PostEmptyAsync(client, "stream/tokens", key, ct);
        var token = RealtimeOptions.Required(body, "token", key);
        if (!token.StartsWith("mwst_", StringComparison.Ordinal) || token.Length is <= 5 or > 4096 || token.Contains(key, StringComparison.Ordinal)
            || token.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.' or '~'))
            || Property(body, "expires_in") is not { ValueKind: JsonValueKind.Number } ttl || !ttl.TryGetInt32(out var seconds)
            || seconds is <= 0 or > 60 || now + seconds <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            throw new JsonException("Invalid MeetWave token response.");
        return new() { Token = token, ExpiresAt = now + seconds, Url = "wss://stream.meetwave.io/v1/stream" };
    }

    private static async Task<JsonElement> PostEmptyAsync(HttpClient client, string path, string key, CancellationToken ct)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, path);
        message.Headers.Authorization = new("Bearer", key);
        using var response = await NativeHttp.SendAsync(client, message, ct, errorText: _ => "MeetWave request failed.");
        return await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
    }

    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct) => HttpFileTranscription.StreamAsync(this, request, headers, ct);

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var fields = Read(Id, options, new HashSet<string>());
        var format = StringOption(fields, "response_format");
        var id = StringOption(fields, "transcript_id");
        if (Live(model))
        {
            if (id is null || audio.Length != 0 || fields.ContainsKey("audio_url"))
                throw new ProviderRequestException("A stopped MeetWave stream requires its transcript_id only.");
        }
        else
        {
            if (model != "batch" || id != null) throw new ProviderRequestException("Select MeetWave batch for file transcription.");
            var body = fields.Where(x => x.Key is "language" or "speakers" or "speaker_names" or "speakers_expected" or "webhook_url")
                .ToDictionary(x => x.Key, x => x.Value);
            if (!string.IsNullOrWhiteSpace(language)) Set(body, "language", language);
            var sent = new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase);
            if (StringOption(fields, "audio_url") is { } url)
            {
                if (audio.Length != 0 || !Uri.TryCreate(url, UriKind.Absolute, out var link) || link.Scheme is not ("http" or "https"))
                    throw new ProviderRequestException("Send a single HTTP(S) audio URL or one file.");
                Set(body, "audio_url", url);
            }
            else
            {
                if (audio.CanSeek && audio.Length is 0 or > 350_000_000) throw new ProviderRequestException("Invalid MeetWave file size.");
                var upload = await PostEmptyAsync(client, "uploads", key, ct);
                if (String(upload, "id") is not { Length: > 3 and <= 64 } uploadId || !NativeVideoMedia.ValidId(uploadId)
                    || !uploadId.StartsWith("up_", StringComparison.Ordinal) || String(upload, "method") is not (null or "PUT")
                    || !Uri.TryCreate(String(upload, "upload_url"), UriKind.Absolute, out var target) || target.Scheme != "https" || target.UserInfo.Length != 0)
                    throw new JsonException("Invalid MeetWave upload ticket.");
                // This signed URL is a separate credential. Never add authorization, idempotency or other caller headers.
                using var put = await client.PutAsync(target, new StreamContent(audio), ct);
                if (!put.IsSuccessStatusCode) throw new ProviderRequestException("MeetWave file upload failed.", 502);
                Set(body, "upload_id", uploadId);
                sent.TryAdd("Idempotency-Key", uploadId);
            }
            var (created, _) = await NativeHttp.PostJsonAsync(client, "transcriptions", body, NativeHttp.Bearer(key), sent, Json, ct);
            id = String(created, "id");
        }
        if (id is null || !id.StartsWith("tr_", StringComparison.Ordinal) || !NativeVideoMedia.ValidId(id))
            throw new ProviderRequestException("Invalid MeetWave transcript ID.");
        var path = "transcriptions/" + Uri.EscapeDataString(id);
        for (var poll = 0; poll < 720; poll++)
        {
            using var response = await SendAsync(client, HttpMethod.Get, path, null, "Bearer", key, new Dictionary<string, string>(), ct);
            var job = SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key);
            if (String(job, "id") != id) throw new JsonException("MeetWave transcript ID mismatch.");
            switch (String(job, "status"))
            {
                case "queued": case "processing": await Task.Delay(TimeSpan.FromSeconds(5), ct); continue;
                case "failed": throw new ProviderRequestException("MeetWave transcription failed: " + String(Property(job, "error"), "code"), 502);
                case "completed": break;
                default: throw new JsonException("Invalid MeetWave status.");
            }
            var transcript = Property(job, "transcript");
            var result = HttpFileTranscription.TimedTranscript(transcript, Id, model, key, "duration", response);
            result.Language = String(transcript, "language");
            result.Words = Array(Property(transcript, "segments")).SelectMany(row => HttpFileTranscription.Timings(row, "words", "text")).ToArray();
            var cost = ReportedProviderCost.Amount(Property(Property(job, "billing"), "cost_usd"));
            result.ProviderMetadata = ReportedProviderCost.Attach(Metadata(Id, job), cost);
            if (format is "txt" or "text" or "srt" or "vtt")
            {
                using var export = await SendAsync(client, HttpMethod.Get, path + "/" + (format == "text" ? "txt" : format), null,
                    "Bearer", key, new Dictionary<string, string>(), ct);
                result.Text = await export.Content.ReadAsStringAsync(ct);
            }
            return result;
        }
        throw new ProviderRequestException("MeetWave transcription timed out.", 504);
    }
}
