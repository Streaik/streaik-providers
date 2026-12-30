using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class VoizumRegistration
{
    public static IServiceCollection AddVoizum(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, VoizumProvider.Id, "https://voizum.com/api/");
        PublicMediaDelivery.AddClient(services, VoizumProvider.Assets);
        return services.AddProvider<VoizumProvider>(VoizumProvider.Id, "Idempotency-Key");
    }
}

internal sealed partial class VoizumProvider(IHttpClientFactory clients, IProviderCredentials credentials, TimeProvider? time = null)
    : IModelListingProvider, ISpeechProvider, ITranscriptionProvider, IChatAudioRoutingProvider, IVideoProvider
{
    internal const string Id = "voizum", Assets = "voizum-assets";
    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct) => StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct);
    public bool IsSpeechModel(string model) => model is "tts" or "dialogue";
    public bool IsTranscriptionModel(string model) => model == "subtitles";

    private static HttpRequestMessage Request(string path, string key, HttpContent? body = null, IReadOnlyDictionary<string, string>? headers = null)
    {
        var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, path) { Content = body };
        if (path.StartsWith("v3/", StringComparison.Ordinal)) request.Headers.Add("X-Api-Key", key);
        else request.Headers.Authorization = new("Bearer", key);
        if (headers?.TryGetValue("Idempotency-Key", out var token) == true && body is not null)
            request.Headers.Add("Idempotency-Key", token);
        return request;
    }

    private async Task<JsonElement> SendJobAsync(string path, string key, CancellationToken ct, HttpContent? body = null,
        IReadOnlyDictionary<string, string>? headers = null)
    {
        using var request = Request(path, key, body, headers);
        using var client = clients.CreateClient(Id);
        using var response = await NativeHttp.SendAsync(client, request, ct, errorCode: root => String(Property(root, "error"), "code"));
        var root = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var data = path.StartsWith("v3/", StringComparison.Ordinal) ? Property(root, "data") : root;
        if (data.ValueKind != JsonValueKind.Object) throw new JsonException("Missing Voizum result.");
        return SafeResult(data, key);
    }

    private static string JobId(JsonElement job, string name)
        => String(job, name) is { } id && NativeVideoMedia.ValidId(id) ? id : throw new JsonException("Invalid Voizum job ID.");

    private async Task<JsonElement> FinishAsync(JsonElement created, string path, string key, CancellationToken ct)
    {
        var final = await MediaJobs.PollAsync(created, job => String(job, "status") switch
        {
            "queued" or "processing" => 2, "done" => null,
            "error" or "canceled" => throw new UpstreamHttpException(HttpStatusCode.BadGateway, NativeVideoMedia.Failure(job, key, "Voizum job failed or canceled.")),
            _ => throw new JsonException("Unexpected Voizum job status.")
        }, (_, token) => SendJobAsync(path, key, token), time ?? TimeProvider.System, ct);
        var result = ToObject(created);
        foreach (var field in final.EnumerateObject()) result[field.Name] = Copy(field.Value);
        return JsonSerializer.SerializeToElement(result);
    }

    // Authenticate only the fixed API path, never a URL from a response body or redirect.
    private async Task<(ArraySegment<byte> Data, string Mime)> DownloadAsync(string path, string key, string expected, CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        using var request = Request(path, key);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        var limit = expected.StartsWith("video/", StringComparison.Ordinal) ? NativeVideoMedia.InlineLimit : 100 * 1024 * 1024;
        (ArraySegment<byte> Data, string Mime) file;
        if (response.StatusCode == HttpStatusCode.Found && response.Headers.Location is { IsAbsoluteUri: true } url)
        {
            if (url.AbsoluteUri.Contains(key, StringComparison.Ordinal)) throw new IOException("Invalid Voizum redirect.");
            using var assets = clients.CreateClient(Assets);
            file = await PublicMediaDelivery.DownloadBytesAsync(assets, url.AbsoluteUri, expected, limit, ct);
        }
        else
        {
            await NativeHttp.EnsureSuccessAsync(response, request, client.DefaultRequestHeaders, ct);
            var mime = response.Content.Headers.ContentType?.MediaType;
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            file = (await BoundedBytesAsync(stream, limit, ct), mime is null or "application/octet-stream" ? expected : mime);
        }
        if (file.Data.Count == 0 || file.Mime != expected && !(expected == "audio/mpeg" && file.Mime == "audio/mp3"))
            throw new IOException("Invalid Voizum media response.");
        return file;
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model) || request.ResponseFormat is not (null or "mp3" or "audio/mpeg") || request.StreamFormat is not (null or "audio"))
            throw new ProviderRequestException("Voizum speech returns completed MP3 files only.", 422);
        var dialogue = request.Model == "dialogue";
        var fields = MediaJobs.Options(Id, request.AdditionalProperties, "speed", "language", "loudness_normalization", "voice", "voice_id",
            dialogue ? "turns" : "tone", dialogue ? "match_voice_levels" : "webhook_url");
        if (request.Speed is { } speed) Set(fields, "speed", speed);
        if (dialogue)
        {
            var turns = Array(fields.GetValueOrDefault("turns")).ToArray();
            if (turns.Length is < 2 or > 100 || turns.Any(t => string.IsNullOrWhiteSpace(String(t, "text")) || string.IsNullOrWhiteSpace(String(t, "voice_id")))
                || turns.Select(t => String(t, "voice_id")).Distinct().Count() > 5 || turns.Sum(t => String(t, "text")!.Length) > 600000)
                throw new ProviderRequestException("Voizum dialogue requires 2–100 explicit text and voice_id turns with up to five voices.");
            fields.Remove("voice_id");
        }
        else
        {
            var voice = request.Voice ?? StringOption(fields, "voice_id") ?? StringOption(fields, "voice");
            if (string.IsNullOrWhiteSpace(voice) || string.IsNullOrWhiteSpace(request.Input) || request.Input.Length > 600000)
                throw new ProviderRequestException("Voizum requires a saved voice ID and 1–600000 characters.");
            Set(fields, "voice_id", voice);
            Set(fields, "text", request.Input);
        }
        fields.Remove("voice");
        var key = RequiredKey(credentials, Id);
        var created = await SendJobAsync(dialogue ? "v1/tts/dialogue" : "v1/tts", key, ct, JsonContent.Create(fields), dialogue ? null : headers);
        var path = $"v1/tts/{JobId(created, "job_id")}";
        var job = await FinishAsync(created, path, key, ct);
        var (bytes, mime) = await DownloadAsync(path + "/audio", key, "audio/mpeg", ct);
        var details = ToObject(job);
        if (String(job, "timestamps_url") is { Length: > 0 })
        {
            try { details["timestamps"] = Copy(await SendJobAsync(path + "/timestamps", key, ct)); }
            catch (UpstreamHttpException error) when (error.StatusCode == HttpStatusCode.NotFound) { }
        }
        return MediaJobs.Speech(Id, bytes, mime, JsonSerializer.SerializeToElement(details), UsageCounts(job, "credits_charged", "duration_seg"));
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Unknown Voizum transcription model.");
        var fields = MediaJobs.FileOptions(Id, audio, options, "line_length");
        if (audio.CanSeek && audio.Length > 100 * 1024 * 1024) throw new ProviderRequestException("Voizum file exceeds 100 MB.", 413);
        if (!string.IsNullOrWhiteSpace(language)) Set(fields, "language", language);
        using var form = new MultipartFormDataContent();
        AddFile(form, "file", audio, mediaType, fileName);
        AddFields(form, ToObject(fields));
        var key = RequiredKey(credentials, Id);
        var created = await SendJobAsync("v1/subtitles", key, ct, form);
        var path = $"v1/subtitles/{JobId(created, "id")}";
        var job = await FinishAsync(created, path, key, ct);
        var file = await SendJobAsync(path + "/file?format=json", key, ct);
        var data = ToObject(job);
        foreach (var field in file.EnumerateObject()) data[field.Name] = Copy(field.Value);
        var transcript = JsonSerializer.SerializeToElement(data);
        return MediaJobs.Transcript(Id, transcript, transcript, UsageCounts(job, "duration_seconds", "credits_charged", "free_seconds_used"), subtitles: true);
    }
}
