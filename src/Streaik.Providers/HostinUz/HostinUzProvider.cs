using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class HostinUzRegistration
{
    public static IServiceCollection AddHostinUz(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, HostinUzProvider.Id, (_, client) =>
        {
            client.BaseAddress = new("https://api.hostin.uz/v1/");
            client.Timeout = TimeSpan.FromMinutes(3); // Speech can wait for up to 120 seconds.
        });
        PublicMediaDelivery.AddClient(services, HostinUzProvider.Assets);
        return services.AddProvider<HostinUzProvider>(HostinUzProvider.Id, "Idempotency-Key");
    }
}

internal sealed class HostinUzProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IChatAudioRoutingProvider, ISpeechProvider, ITranscriptionProvider
{
    internal const string Id = "hostinuz", Assets = "hostinuz-assets";
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "text", "file", "stream", "stream_format", "headers" };

    private static bool Segment(string? value) => value is { Length: > 0 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    public bool IsSpeechModel(string model) => model == "tts" || model.StartsWith("tts/", StringComparison.Ordinal) && Segment(model[4..]);
    public bool IsTranscriptionModel(string model) => model == "stt";

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var model in StaticModelListing.Read(Id, ct)) yield return model;
        using var client = clients.CreateClient(Id);
        var catalog = await NativeHttp.GetAsync<JsonElement>(client, "voices", _ => { }, ct);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var voice in MediaHttp.Array(Property(catalog, "voices")))
        {
            if (String(voice, "id") is not { } id || !Segment(id) || !seen.Add(id)) continue;
            var details = new[] { "gender", "lang", "type", "engine", "character" }.Select(field => String(voice, field));
            yield return new() { Id = $"tts/{id}", Type = "speech", Tags = ["voice"], OwnedBy = "HOSTIN.UZ",
                Name = String(voice, "name") ?? id, Description = string.Join(", ", details.Where(v => !string.IsNullOrWhiteSpace(v))) };
        }
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("Select a HOSTIN.UZ speech model.");
        if (request.Speed is not (null or 1)) throw new ProviderRequestException("Use style to control HOSTIN.UZ speech pace.", 422);
        var options = Read(Id, request.AdditionalProperties, Controls, legacyMetadata: true);
        var format = StringOption(options, "format") ?? request.ResponseFormat ?? "mp3";
        if (format is not ("mp3" or "wav")) throw new ProviderRequestException("HOSTIN.UZ jobs support mp3 or wav.");
        var voice = request.Model == "tts" ? request.Voice ?? StringOption(options, "voice") : request.Model[4..];
        var payload = new { text = request.Input, voice, format, lang = StringOption(options, "lang") ?? StringOption(options, "language"),
            style = StringOption(options, "style") ?? request.Instructions,
            fallback = Optional(options, "fallback"), wait = Optional(options, "wait") ?? JsonSerializer.SerializeToElement(true),
            callback_url = StringOption(options, "callback_url"), metadata = Optional(options, "metadata") };

        var key = RequiredKey(credentials, Id);
        using var content = JsonContent.Create(payload, options: Json);
        var job = await RunAsync("tts", content, key, headers, ct);
        var url = ResultUrl(job, "audio_url", "audio");
        using var assets = clients.CreateClient(Assets);
        var fallback = (String(job, "format") ?? format) == "wav" ? "audio/wav" : "audio/mpeg";
        var (bytes, mime) = await PublicMediaDelivery.DownloadBytesAsync(assets, url, fallback, NativeVideoMedia.InlineLimit, ct);
        if (bytes.Count == 0) throw new IOException("HOSTIN.UZ returned empty speech audio.");
        var audio = new ByteArrayContent(bytes.Array!, bytes.Offset, bytes.Count);
        audio.Headers.ContentType = new(mime);
        var safe = SafeResult(job, key, url);
        return new SpeechProviderResponse(audio, Metadata(Id, safe)) { Usage = Usage(safe, cachedSpeech: String(safe, "engine") == "cache"), ResponseBody = safe };
    }

    private static JsonElement? Optional(Dictionary<string, JsonElement> options, string field)
        => options.TryGetValue(field, out var value) ? value : null;

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Select the HOSTIN.UZ transcription model.");
        var fields = Read(Id, options, Controls, legacyMetadata: true);
        using var form = new MultipartFormDataContent();
        if (StringOption(fields, "url") is { Length: > 0 } link)
        {
            if (!audio.CanSeek || audio.Length != 0) throw new ProviderRequestException("Supply a file or a video URL, not both.");
            form.Add(new StringContent(link), "url");
        }
        else
        {
            if (audio.CanSeek && audio.Length == 0) throw new ProviderRequestException("Expected a file or video URL.");
            AddFile(form, "file", audio, mediaType, fileName);
        }
        if (StringOption(fields, "callback_url") is { } callback) form.Add(new StringContent(callback), "callback_url");
        if (fields.TryGetValue("metadata", out var metadata)) form.Add(new StringContent(metadata.ToString()), "metadata");

        var key = RequiredKey(credentials, Id);
        var job = await RunAsync("stt", form, key, headers, ct);
        var srt = StringOption(fields, "response_format") == "srt";
        JsonElement result = default;
        string? captions = null;
        var field = srt ? "srt_url" : "result_url";
        if (srt || String(job, field) is { Length: > 0 })
        {
            using var assets = clients.CreateClient(Assets);
            using var request = new HttpRequestMessage(HttpMethod.Get, ResultUrl(job, field, "stt"));
            using var response = await NativeHttp.SendAsync(assets, request, ct);
            await response.Content.LoadIntoBufferAsync(NativeVideoMedia.InlineLimit, ct);
            if (srt) captions = await response.Content.ReadAsStringAsync(ct);
            else result = SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key);
        }
        var safe = SafeMediaResult(job, key, new[] { "result_url", "srt_url" }.Select(name => String(job, name)).OfType<string>());
        var body = result.ValueKind == JsonValueKind.Object ? result : safe;
        return new()
        {
            Text = captions ?? String(body, "text") ?? String(safe, "text") ?? throw new JsonException("Missing HOSTIN.UZ transcript."),
            Language = String(body, "language") ?? String(safe, "language"),
            DurationInSeconds = HttpFileTranscription.Number(safe, "duration") ?? HttpFileTranscription.Number(body, "duration"),
            Segments = TranscriptionJson.Timings(Property(body, "segments"), "text").ToArray(),
            Usage = Usage(safe), ProviderMetadata = Metadata(Id, safe),
            Response = new() { ModelId = model, Timestamp = DateTime.UtcNow, Body = body }
        };
    }

    private async Task<JsonElement> RunAsync(string kind, HttpContent content, string key, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        var submission = new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase);
        submission.TryAdd("Idempotency-Key", Guid.NewGuid().ToString("N"));
        using var response = await SendAsync(client, HttpMethod.Post, kind, content, "Bearer", key, submission, ct,
            errorCode: body => String(Property(body, "error"), "code"));
        var job = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var id = String(job, "id");
        for (var poll = 0; ; poll++)
        {
            ct.ThrowIfCancellationRequested();
            if (String(job, "type") is { } type && type != kind || String(job, "id") != id)
                throw new JsonException("Unexpected HOSTIN.UZ job identity.");
            switch (String(job, "status"))
            {
                case "done": return job;
                case "error":
                    var error = Property(SafeResult(job, key), "error");
                    throw new UpstreamHttpException(HttpStatusCode.BadGateway,
                        ProviderErrorText.Sanitize(String(error, "message"), [key]) ?? "HOSTIN.UZ job failed.") { NativeCode = String(error, "code") };
                case "queued" or "running" when Segment(id):
                    if (poll >= 180) throw new UpstreamHttpException(HttpStatusCode.GatewayTimeout, "HOSTIN.UZ job did not finish.");
                    job = await NativeHttp.GetAsync<JsonElement>(client, $"jobs/{id}?wait=60", NativeHttp.Bearer(key), ct);
                    break;
                default: throw new JsonException("Invalid HOSTIN.UZ job status or ID.");
            }
        }
    }

    private static string ResultUrl(JsonElement job, string field, string folder)
    {
        var uri = PublicMediaDelivery.RequirePublicHttpsUri(String(job, field));
        if (uri.Host != "api.hostin.uz" || !uri.IsDefaultPort || uri.Segments.Length != 4
            || !uri.AbsolutePath.StartsWith($"/v1/{folder}/", StringComparison.Ordinal) || uri.AbsolutePath.Contains('%'))
            throw new IOException("Unexpected HOSTIN.UZ result location.");
        return uri.AbsoluteUri;
    }

    // Only the completed job reports the charge in Voice tokens. Never publish it as a monetary price.
    private static JsonElement? Usage(JsonElement job, bool cachedSpeech = false)
    {
        var counters = new Dictionary<string, JsonElement>();
        foreach (var name in new[] { "chars", "duration", "cost" })
            if (Property(job, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetDecimal(out var count) && count >= 0)
                counters[name] = value;
        if (cachedSpeech) Set(counters, "cost", 0);
        return counters.Count == 0 ? null : JsonSerializer.SerializeToElement(counters);
    }
}
