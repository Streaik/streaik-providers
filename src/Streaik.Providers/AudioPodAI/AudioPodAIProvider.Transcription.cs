using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.AudioPodAI;

internal sealed partial class AudioPodAIProvider
{
    private static readonly HashSet<string> AsrControls = new(StringComparer.OrdinalIgnoreCase) { "model", "file", "files", "stream" };
    private static readonly string[] AsrFields = ["language", "enable_speaker_diarization", "min_speakers", "max_speakers",
        "enable_word_timestamps", "enable_confidence_scores"];

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request["stream"].Count > 0 && request["stream"] != "false")
            throw new ProviderRequestException("AudioPod transcription is batch only.", 422);
        if (request.Files.Count == 0 || request.Files.Any(file => file.Length == 0 || file.Name is not ("file" or "files")))
            throw new ProviderRequestException("At least one nonempty audio or video file is required.");
        var options = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in request)
        {
            if (AsrControls.Contains(name)) continue;
            if (value.Count != 1) throw new ProviderRequestException($"Provide one '{name}' value.");
            if (name is Id or "providerOptions" or "providerMetadata")
            {
                try { options[name] = JsonSerializer.Deserialize<JsonElement>(value.ToString(), Json); }
                catch (JsonException) { throw new ProviderRequestException($"'{name}' must be valid JSON."); }
            }
            else options[name] = JsonSerializer.SerializeToElement(value.ToString(), Json);
        }
        var fields = NativeMediaOptions.Read(Id, options, AsrControls, legacyMetadata: true);
        var format = NativeMediaOptions.StringOption(fields, "response_format") ?? "json";
        var (upstream, mime) = format switch
        {
            "json" or "verbose_json" => ("json", "application/json"),
            "text" or "txt" => ("txt", "text/plain"),
            "srt" => ("srt", "application/x-subrip"),
            "vtt" => ("vtt", "text/vtt"),
            _ => throw new ProviderRequestException("AudioPod transcription supports JSON, text, SRT, and VTT on this route.", 422)
        };
        using var form = TranscriptionForm(model, fields);
        foreach (var file in request.Files) AddFile(form, "files", file);
        return await WithinJobBudgetAsync(async token =>
        {
            using var client = clients.CreateClient(Id);
            var key = RequiredKey(credentials, Id);
            using var transcript = await TranscribeJobAsync(client, key, form, upstream, token);
            string content;
            if (upstream == "json")
            {
                var raw = await ReadTranscriptAsync(transcript, key, token);
                var result = Copy(raw)!.AsObject();
                result["text"] = TranscriptText(raw);
                content = result.ToJsonString(Json);
            }
            else content = await transcript.Content.ReadAsStringAsync(token);
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(content, Encoding.UTF8, mime) };
            foreach (var (name, value) in NativeHttp.SafeResponseMetadataHeaders(transcript))
                if (!name.StartsWith("Content-", StringComparison.OrdinalIgnoreCase)) response.Headers.TryAddWithoutValidation(name, value);
            return response;
        }, ct);
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (audio.CanSeek && audio.Length == audio.Position) throw new ProviderRequestException("Audio must not be empty.");
        var fields = NativeMediaOptions.Read(Id, options, AsrControls, legacyMetadata: true);
        if (!string.IsNullOrWhiteSpace(language)) NativeMediaOptions.Set(fields, "language", language);
        using var form = TranscriptionForm(model, fields);
        var (mime, extension) = HttpFileTranscription.FileType(mediaType);
        AddFile(form, "files", audio, mime, Path.HasExtension(fileName) ? fileName : $"recording.{extension}");
        return await WithinJobBudgetAsync(async token =>
        {
            using var client = clients.CreateClient(Id);
            var key = RequiredKey(credentials, Id);
            using var transcript = await TranscribeJobAsync(client, key, form, "json", token);
            var raw = await ReadTranscriptAsync(transcript, key, token);
            return HttpSpeechMedia.Transcript(Id, raw, TranscriptText(raw), String(raw, "detected_language") ?? language,
                HttpSpeechMedia.Number(raw, "total_duration"), HttpSpeechMedia.Segments(Property(raw, "segments"), "start", "end"), transcript);
        }, ct);
    }

    private MultipartFormDataContent TranscriptionForm(string model, Dictionary<string, JsonElement> fields)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Select an AudioPod transcription tier.", 422);
        var form = new MultipartFormDataContent();
        try
        {
            if (model != "standard") form.Add(new StringContent(model), "model_type");
            foreach (var name in AsrFields)
                if (fields.TryGetValue(name, out var value) && value.ValueKind != JsonValueKind.Null)
                    form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);
            return form;
        }
        catch { form.Dispose(); throw; }
    }

    private static async Task<HttpResponseMessage> TranscribeJobAsync(HttpClient client, string key, HttpContent form, string format, CancellationToken ct)
    {
        using var started = await SubmitAsync(client, key, "transcription/transcribe-upload", form, ct);
        var (_, route) = await WaitAsync(client, started, key, "transcription/jobs/", "", TimeSpan.FromSeconds(10), ct);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{route}/transcript?format={format}");
        Auth(key)(request.Headers);
        return await NativeHttp.SendAsync(client, request, ct);
    }

    private static async Task<JsonElement> ReadTranscriptAsync(HttpResponseMessage response, string key, CancellationToken ct)
    {
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        if (raw.ValueKind != JsonValueKind.Object || Property(raw, "segments").ValueKind != JsonValueKind.Array)
            throw new JsonException("Invalid AudioPod transcript.");
        var result = Copy(raw)!.AsObject();
        result.Remove("job_id");
        return NativeMediaOptions.SafeResult(JsonSerializer.SerializeToElement(result, Json), key);
    }

    private static string TranscriptText(JsonElement raw) => String(raw, "text") ?? string.Join(' ', Array(Property(raw, "segments"))
        .Select(segment => (String(segment, "text") ?? throw new JsonException("Missing AudioPod segment text.")).Trim())
        .Where(text => text.Length > 0));
}
