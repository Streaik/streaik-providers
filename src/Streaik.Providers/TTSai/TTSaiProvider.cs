using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class TTSaiRegistration
{
    public static IServiceCollection AddTTSai(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, TTSaiProvider.Id, "https://api.tts.ai/v1/");
        PublicMediaDelivery.AddClient(services, TTSaiProvider.Assets);
        return services.AddProvider<TTSaiProvider>(TTSaiProvider.Id);
    }
}

internal sealed class TTSaiProvider(IHttpClientFactory clients, IProviderCredentials credentials, TimeProvider? time = null)
    : IModelListingProvider, ISpeechProvider, ITranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "ttsai", Assets = "ttsai-assets";
    private static readonly string[] Recognition = ["whisper", "faster-whisper", "sensevoice"];
    public bool IsTranscriptionModel(string model) => Recognition.Contains(model) || model.StartsWith("stt/", StringComparison.Ordinal)
        && NativeVideoMedia.ValidId(model[4..]);
    public bool IsSpeechModel(string model) => !IsTranscriptionModel(model) && model.Split('/') is { Length: 1 or 2 } parts
        && parts.All(NativeVideoMedia.ValidId) && !Recognition.Contains(parts[0]) && parts[0] != "stt";

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var key = credentials.GetApiKey(Id);
        if (string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var auth = NativeHttp.Bearer(key);
        var models = await NativeHttp.GetAsync<JsonElement>(client, "models/", auth, ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (Property(models, "models") is not { ValueKind: JsonValueKind.Array } rows) throw new JsonException("Missing TTSai models.");
        foreach (var row in rows.EnumerateArray())
        {
            if (String(row, "id") is not { } native || !NativeVideoMedia.ValidId(native) || String(row, "type") is not ("tts" or "stt")) continue;
            var speech = String(row, "type") == "tts";
            var model = speech || Recognition.Contains(native) ? native : $"stt/{native}";
            if (speech && !IsSpeechModel(model) || !seen.Add(model)) continue;
            yield return new() { Id = model, Name = String(row, "name") ?? native, OwnedBy = "TTSai", Type = speech ? "speech" : "transcription",
                Description = string.Join(", ", Array(Property(row, "languages")).Select(x => x.ToString())) };
        }
        // The documented models response can contain only TTS rows.
        foreach (var model in Recognition)
            if (seen.Add(model)) yield return new() { Id = model, Name = model, OwnedBy = "TTSai", Type = "transcription" };
        var voices = await NativeHttp.GetAsync<JsonElement>(client, "voices/", auth, ct);
        if (Property(voices, "voices") is not { ValueKind: JsonValueKind.Array } entries) throw new JsonException("Missing TTSai voices.");
        foreach (var row in entries.EnumerateArray())
        {
            if (String(row, "model") is not { } model || !seen.Contains(model) || !IsSpeechModel(model) || model.Contains('/')
                || String(row, "id") is not { } voice || !NativeVideoMedia.ValidId(voice) || !seen.Add($"{model}/{voice}")) continue;
            yield return new() { Id = $"{model}/{voice}", Name = String(row, "name") ?? voice, OwnedBy = "TTSai", Type = "speech", Tags = ["voice"],
                Description = string.Join(" · ", new[] { model, String(row, "language"), String(row, "gender") }.OfType<string>()) };
        }
    }

    private static void Credits(HttpResponseMessage response, JsonObject fields)
    {
        if (!fields.ContainsKey("credits_used") && response.Headers.TryGetValues("X-Credits-Used", out var values)
            && decimal.TryParse(values.FirstOrDefault(), NumberStyles.Number, CultureInfo.InvariantCulture, out var credits))
            fields["credits_used"] = credits;
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model) || string.IsNullOrWhiteSpace(request.Input) || request.StreamFormat is not (null or "audio"))
            throw new ProviderRequestException("Expected a TTSai speech model, text and file output.");
        var fields = MediaJobs.Options(Id, request.AdditionalProperties, "voice", "format", "language", "speed", "instructions", "pronunciations");
        var parts = request.Model.Split('/');
        var voice = parts.ElementAtOrDefault(1) ?? request.Voice ?? StringOption(fields, "voice");
        if (string.IsNullOrWhiteSpace(voice)) throw new ProviderRequestException("TTSai requires a voice.");
        var format = request.ResponseFormat ?? StringOption(fields, "format") ?? "mp3";
        var fallback = format switch { "mp3" => "audio/mpeg", "wav" or "ogg" or "flac" => $"audio/{format}",
            _ => throw new ProviderRequestException("Unsupported TTSai format.", 422) };
        Set(fields, "model", parts[0]);
        Set(fields, "text", request.Input);
        Set(fields, "voice", voice);
        Set(fields, "format", format);
        if (request.Speed is { } speed) Set(fields, "speed", speed);
        if (request.Instructions is { } instructions) Set(fields, "instructions", instructions);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var response = await SendAsync(client, HttpMethod.Post, "tts/", JsonContent.Create(fields), "Bearer", key, headers, ct);
        var mime = response.Content.Headers.ContentType?.MediaType;
        const int limit = 100 * 1024 * 1024;
        JsonObject metadata = new();
        ArraySegment<byte> bytes;
        if (mime == "application/json")
        {
            var queued = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
            if (String(queued, "uuid") is not { Length: > 0 } uuid) throw new JsonException("Missing TTSai job UUID.");
            var final = await MediaJobs.PollAsync(queued, state => String(state, "status") switch
            {
                "queued" or "processing" => 1.5, "completed" => null,
                "failed" => throw new UpstreamHttpException(HttpStatusCode.BadGateway, NativeVideoMedia.Failure(state, key, "TTSai speech failed.")),
                _ => throw new JsonException("Unexpected TTSai job status.")
            }, (_, token) => NativeHttp.GetAsync<JsonElement>(client, $"speech/results/?uuid={Uri.EscapeDataString(uuid)}", NativeHttp.Bearer(key), token),
                time ?? TimeProvider.System, ct);
            if (String(final, "result_url") is not { Length: > 0 } url || url.Contains(key, StringComparison.Ordinal))
                throw new JsonException("Invalid TTSai result URL.");
            using var assets = clients.CreateClient(Assets);
            (bytes, mime) = await PublicMediaDelivery.DownloadBytesAsync(assets, url, fallback, limit, ct);
            metadata = ToObject(queued);
            foreach (var field in final.EnumerateObject()) metadata[field.Name] = Copy(field.Value);
            metadata.Remove("result_url");
        }
        else
        {
            if (mime is null or "application/octet-stream") mime = fallback;
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            bytes = await BoundedBytesAsync(stream, limit, ct);
        }
        metadata["audioFormat"] = mime switch
        {
            "audio/mpeg" or "audio/mp3" => "mp3", "audio/wav" or "audio/x-wav" => "wav", "audio/flac" or "audio/x-flac" => "flac",
            "audio/ogg" => "ogg", _ => throw new JsonException("Invalid TTSai audio type.")
        };
        Credits(response, metadata);
        var safe = SafeResult(JsonSerializer.SerializeToElement(metadata), key);
        return MediaJobs.Speech(Id, bytes, mime, safe, NativeUsage(safe) ?? UsageCounts(safe, "credits_used"));
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Unknown TTSai transcription model.");
        var fields = MediaJobs.FileOptions(Id, audio, options, "diarize", "timestamps");
        if (audio.CanSeek && audio.Length > 500 * 1024 * 1024) throw new ProviderRequestException("TTSai file exceeds 500 MB.", 413);
        Set(fields, "model", model.StartsWith("stt/", StringComparison.Ordinal) ? model[4..] : model);
        if (!string.IsNullOrWhiteSpace(language)) Set(fields, "language", language);
        using var form = new MultipartFormDataContent();
        AddFile(form, "file", audio, mediaType, fileName);
        AddFields(form, ToObject(fields));
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var response = await SendAsync(client, HttpMethod.Post, "stt/", form, "Bearer", key, headers, ct);
        var raw = ToObject(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct));
        Credits(response, raw);
        var data = SafeResult(JsonSerializer.SerializeToElement(raw), key);
        return MediaJobs.Transcript(Id, data, data, NativeUsage(data) ?? UsageCounts(data, "credits_used", "duration"));
    }
}
