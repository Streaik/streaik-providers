using System.Globalization;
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

public static class CantoGenRegistration
{
    public static IServiceCollection AddCantoGen(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, CantoGenProvider.Id, static (_, client) =>
        {
            client.BaseAddress = new("https://api.canto-gen.com/v1/");
            client.Timeout = TimeSpan.FromMinutes(3);
        });
        PublicMediaDelivery.AddClient(services, CantoGenProvider.Assets);
        return services.AddProvider<CantoGenProvider>(CantoGenProvider.Id);
    }
}

internal sealed class CantoGenProvider(IHttpClientFactory clients, IProviderCredentials credentials, TimeProvider? clock = null)
    : IModelListingProvider, ISpeechProvider, ITranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "cantogen", Assets = "cantogen-assets";
    private const string Tts = "cantogen-tts", Asr = "cantogen-asr";
    public bool IsSpeechModel(string model) => model == Tts || model.StartsWith(Tts + "/", StringComparison.Ordinal)
        && NativeVideoMedia.ValidId(model[(Tts.Length + 1)..]);
    public bool IsTranscriptionModel(string model) => model == Asr;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct)) yield return model;
        using var client = clients.CreateClient(Id);
        JsonElement list;
        try { list = await NativeHttp.GetAsync<JsonElement>(client, "voices", _ => { }, ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or OperationCanceledException) { yield break; }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in Array(Property(list, "voices")))
        {
            if (String(row, "slug") is not { } slug || !NativeVideoMedia.ValidId(slug) || !seen.Add(slug)) continue;
            yield return new() { Id = $"{Tts}/{slug}", Type = "speech", Name = String(row, "name") ?? slug, OwnedBy = "Canto-Gen",
                Tags = ["voice"], Description = string.Join(" · ", new[] { String(row, "gender"), String(row, "age") }.OfType<string>()) };
        }
    }

    private static bool Flag(Dictionary<string, JsonElement> fields, string name, bool consume = false)
    {
        if (!fields.TryGetValue(name, out var value)) return false;
        if (!bool.TryParse(value.ToString(), out var enabled)) throw new ProviderRequestException($"{name} must be a boolean.");
        if (consume) fields.Remove(name);
        else Set(fields, name, enabled);
        return enabled;
    }

    private Task<JsonElement> FinishAsync(HttpClient client, string key, JsonElement queued, bool speech, CancellationToken ct)
    {
        var id = String(queued, speech ? "job_id" : "id");
        if (!NativeVideoMedia.ValidId(id)) throw new JsonException("Missing Canto-Gen job identifier.");
        var path = (speech ? "audio/jobs/" : "asr/transcriptions/") + id;
        return MediaJobs.PollAsync(queued, state => String(state, "status") switch
        {
            "queued" or "processing" or "cancelling" => 2,
            "completed" => null,
            "failed" or "cancelled" => throw new UpstreamHttpException(HttpStatusCode.BadGateway, NativeVideoMedia.Failure(state, key, "Canto-Gen job failed.")),
            _ => throw new JsonException("Unexpected Canto-Gen job status.")
        }, (_, token) => NativeHttp.GetAsync<JsonElement>(client, path, NativeHttp.Bearer(key), token), clock ?? TimeProvider.System, ct);
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model) || string.IsNullOrWhiteSpace(request.Input) || request.StreamFormat is not (null or "audio"))
            throw new ProviderRequestException("Canto-Gen requires a speech model, text and file output.");
        var fields = MediaJobs.Options(Id, request.AdditionalProperties, "voice", "design", "style", "emotion", "instruction", "response_format",
            "srt", "async", "seed", "sample_rate", "clone", "reference_audio");
        if (fields.ContainsKey("clone") || fields.ContainsKey("reference_audio")) throw new ProviderRequestException("Voice cloning is not supported.", 422);
        var voice = request.Model.Split('/').ElementAtOrDefault(1) ?? request.Voice ?? StringOption(fields, "voice");
        var hasVoice = !string.IsNullOrWhiteSpace(voice);
        if (fields.ContainsKey("design") == hasVoice) throw new ProviderRequestException("Choose a voice or design, not both.");
        if (hasVoice) Set(fields, "voice", voice);
        else fields.Remove("voice");
        if (request.Instructions is { } instruction) Set(fields, "instruction", instruction);
        var format = request.ResponseFormat ?? StringOption(fields, "response_format") ?? "mp3";
        var fallback = format switch { "mp3" => "audio/mpeg", "wav" => "audio/wav", _ => throw new ProviderRequestException("Expected mp3 or wav.") };
        var subtitles = Flag(fields, "srt");
        var job = Flag(fields, "async", consume: true) || subtitles;
        Set(fields, "model", Tts);
        Set(fields, "text", request.Input);
        Set(fields, "response_format", format);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var response = await SendAsync(client, HttpMethod.Post, job ? "audio/jobs" : "audio/speech", JsonContent.Create(fields),
            "Bearer", key, headers, ct, errorCode: body => String(body, "error"));
        const int limit = 64 * 1024 * 1024;
        ArraySegment<byte> bytes;
        string? mime;
        var metadata = ToObject(new { audioFormat = format });
        if (job)
        {
            var final = await FinishAsync(client, key, await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), true, ct);
            if (String(final, "audio_url") is not { Length: > 0 } url || url.Contains(key, StringComparison.Ordinal))
                throw new JsonException("Invalid Canto-Gen audio URL.");
            using var assets = clients.CreateClient(Assets);
            (bytes, mime) = await PublicMediaDelivery.DownloadBytesAsync(assets, url, fallback, limit, ct);
            foreach (var field in final.EnumerateObject())
                if (field.Name is not ("audio_url" or "poll_url")) metadata[field.Name] = Copy(field.Value);
        }
        else
        {
            mime = response.Content.Headers.ContentType?.MediaType;
            if (mime is null or "application/octet-stream") mime = fallback;
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            bytes = await BoundedBytesAsync(stream, limit, ct);
        }
        if (!mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)) throw new JsonException("Expected Canto-Gen audio.");
        var responseHeaders = NativeHttp.SafeResponseMetadataHeaders(response);
        if (response.Headers.TryGetValues("X-Credits-Charged", out var values) && decimal.TryParse(values.FirstOrDefault(),
            NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var credits))
        {
            metadata["credits_charged"] = credits;
            responseHeaders["X-Credits-Charged"] = credits.ToString(CultureInfo.InvariantCulture);
        }
        var safe = SafeResult(JsonSerializer.SerializeToElement(metadata), key);
        return MediaJobs.Speech(Id, bytes, mime, safe, NativeUsage(safe) ?? UsageCounts(safe, "credits_charged"), responseHeaders);
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Unknown Canto-Gen transcription model.");
        var fields = MediaJobs.FileOptions(Id, audio, options, "async", "response_format", "vocabulary", "storage_path");
        if (fields.ContainsKey("storage_path")) throw new ProviderRequestException("Upload an audio file.");
        var job = Flag(fields, "async", consume: true);
        var format = StringOption(fields, "response_format") ?? "json";
        if (format is not ("json" or "text")) throw new ProviderRequestException("Expected json or text.");
        Set(fields, "model", Asr);
        Set(fields, "response_format", job ? "json" : format);
        if (!string.IsNullOrWhiteSpace(language)) Set(fields, "language", language);
        using var form = new MultipartFormDataContent();
        AddFile(form, "file", audio, mediaType, fileName);
        AddFields(form, ToObject(fields));
        using var client = clients.CreateClient(Id);
        var key = RequiredKey(credentials, Id);
        using var response = await SendAsync(client, HttpMethod.Post, job ? "asr/jobs" : "asr/transcribe", form, "Bearer", key, headers, ct,
            errorCode: body => String(body, "error"));
        var raw = !job && format == "text" ? JsonSerializer.SerializeToElement(new { text = await response.Content.ReadAsStringAsync(ct) })
            : await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        if (job) raw = await FinishAsync(client, key, raw, false, ct);
        var body = SafeResult(raw, key);
        return MediaJobs.Transcript(Id, body, body, NativeUsage(body) ?? UsageCounts(body, "duration_seconds", "charged_hkd"));
    }
}
