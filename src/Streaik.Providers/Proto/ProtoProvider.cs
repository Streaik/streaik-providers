using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class ProtoRegistration
{
    public static IServiceCollection AddProto(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ProtoProvider.Id, "https://v3-api.proto.cx/api/platform/v1/voice/");
        return services.AddProvider<ProtoProvider>(ProtoProvider.Id);
    }
}

internal sealed class ProtoProvider(IHttpClientFactory clients, IProviderCredentials credentials, TimeProvider? clock = null)
    : IModelListingProvider, ISpeechProvider, ITranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "proto";
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private static readonly JsonElement Credit = JsonSerializer.SerializeToElement(new { voice_credits = 1 });
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase) { "model", "teamspace_id", "takeover_secret" };

    // Both hosts resolve a single secret. Never take the teamspace from client model/options fields.
    private (string Team, string Secret) Credential()
    {
        var key = RequiredKey(credentials, Id);
        var split = key.IndexOf(':');
        if (split <= 0 || !NativeVideoMedia.ValidId(key[..split]) || split == key.Length - 1 || key.Any(char.IsWhiteSpace))
            throw new ProviderRequestException("Proto credentials must be teamspace_id:takeover_secret.", 401);
        return (key[..split], key[(split + 1)..]);
    }

    public bool IsSpeechModel(string model) => model == "tts";
    public bool IsTranscriptionModel(string model) => model is "asr" or "asr-async";

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id))) yield break;
        Credential();
        ct.ThrowIfCancellationRequested();
        yield return new() { Id = "tts", Name = "Proto text to speech", Type = "speech", OwnedBy = Id };
        yield return new() { Id = "asr", Name = "Proto transcription", Type = "transcription", OwnedBy = Id };
        yield return new() { Id = "asr-async", Name = "Proto background transcription", Type = "transcription", OwnedBy = Id };
    }

    private static string Language(Dictionary<string, JsonElement> fields, string? language = null)
    {
        var lang = StringOption(fields, "lang") ?? language ?? StringOption(fields, "language");
        return !string.IsNullOrWhiteSpace(lang) ? lang : throw new ProviderRequestException("Proto requires lang.");
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("Unknown Proto speech model.", 404);
        var (team, secret) = Credential();
        var fields = Read(Id, request.AdditionalProperties, Reserved, true);
        var lang = Language(fields);
        var gender = StringOption(fields, "gender") ?? request.Voice;
        var format = StringOption(fields, "response_format") ?? request.ResponseFormat;
        var speed = request.Speed;
        if (fields.TryGetValue("speed", out var rate))
            speed = rate.ValueKind == JsonValueKind.Number && rate.TryGetDouble(out var number) ? number : throw new ProviderRequestException("Invalid Proto speed.");
        if (string.IsNullOrWhiteSpace(request.Input) || request.Input.EnumerateRunes().Count() > 5000)
            throw new ProviderRequestException("Proto requires 1–5000 characters.");
        if (format is not (null or "mp3" or "wav" or "opus" or "aac" or "flac") || gender is not (null or "male" or "female")
            || request.Voice is not (null or "male" or "female") || speed is < 0.25 or > 4)
            throw new ProviderRequestException("Invalid Proto speech format, gender or speed.");
        var body = new { text = request.Input, lang, response_format = format, gender, speed,
            instructions = StringOption(fields, "instructions") ?? request.Instructions };
        using var client = clients.CreateClient(Id);
        using var outbound = NativeHttp.Post($"{team}/tts", body, NativeHttp.Bearer(secret), MediaJob.EmptyHeaders, Json, "audio/*");
        using var response = await NativeHttp.SendAsync(client, outbound, ct);
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentType?.MediaType?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) != true
            || response.Content.Headers.ContentLength == 0) throw new IOException("Proto did not return a recording.");
        return SpeechProviderResponse.TakeAudio(response, body, Metadata(Id, Credit));
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Unknown Proto transcription model.", 404);
        var (team, secret) = Credential();
        var lang = Language(Read(Id, options, Reserved, true), language);
        var mime = mediaType.Split(';')[0].Trim().ToLowerInvariant();
        if (mime is not ("audio/mpeg" or "audio/wav" or "audio/wave")) throw new ProviderRequestException("Proto requires MP3 or WAV audio.", 415);
        var bytes = await BoundedBytesAsync(audio, 15 * 1024 * 1024, ct);
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes.Array!, bytes.Offset, bytes.Count);
        file.Headers.ContentType = new(mime);
        form.Add(file, "file", mime == "audio/mpeg" ? "audio.mp3" : "audio.wav");
        form.Add(new StringContent(lang), "lang");
        using var client = clients.CreateClient(Id);
        var path = $"{team}/{model}";
        JsonElement raw;
        using (var response = await SendAsync(client, HttpMethod.Post, path, form, "Bearer", secret, MediaJob.EmptyHeaders, ct))
        {
            if (response.StatusCode != (model == "asr" ? HttpStatusCode.OK : HttpStatusCode.Accepted))
                throw new JsonException("Unexpected Proto transcription status.");
            raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        }
        if (model == "asr-async") raw = await CompletedAsync(client, path, raw, secret, ct);
        var transcript = model == "asr" ? Property(raw, "transcription") : raw;
        var text = String(transcript, "transcription") ?? throw new JsonException("Missing Proto transcript.");
        var safe = SafeResult(raw, secret);
        return new() { Text = text, Language = String(raw, "lang") ?? lang,
            DurationInSeconds = Property(transcript, "audio_length") is { ValueKind: JsonValueKind.Number } duration ? duration.GetDouble() : null,
            Usage = Credit, ProviderMetadata = Metadata(Id, safe), Response = new() { ModelId = model, Body = safe, Timestamp = time.GetUtcNow().UtcDateTime } };
    }

    private async Task<JsonElement> CompletedAsync(HttpClient client, string path, JsonElement job, string secret, CancellationToken ct)
    {
        var id = String(job, "job_id");
        if (!NativeVideoMedia.ValidId(id)) throw new JsonException("Invalid Proto job ID.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(30), time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        try
        {
            while (String(job, "status") == "pending")
            {
                await Task.Delay(TimeSpan.FromSeconds(3), time, linked.Token);
                job = await NativeHttp.GetAsync<JsonElement>(client, $"{path}/{id}", NativeHttp.Bearer(secret), linked.Token);
                if (String(job, "job_id") != id) throw new JsonException("Proto job ID mismatch.");
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new ProviderRequestException("Proto transcription timed out.", 504);
        }
        return String(job, "status") switch
        {
            "completed" => job,
            "failed" => throw new UpstreamHttpException(HttpStatusCode.BadGateway, NativeVideoMedia.Failure(job, secret, "Proto transcription failed.")),
            _ => throw new JsonException("Unknown Proto transcription status.")
        };
    }
}
