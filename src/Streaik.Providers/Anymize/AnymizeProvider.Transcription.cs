using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Anymize;

internal sealed partial class AnymizeProvider : IRawAudioTranscriptionProvider, ITranscriptionProvider, IChatAudioRoutingProvider
{
    private const string Jobs = "api/v1/transcriptions";
    private static readonly string[] RecognitionFields = ["language", "prompt", "context_bias", "speaker_detection", "timestamps"];

    public bool IsSpeechModel(string model) => false;
    public bool IsTranscriptionModel(string model) => model == "klartext";

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Files.Count != 1 || request.Files.GetFile("file") is not { Length: > 0 } file)
            throw new ProviderRequestException("Expected one nonempty audio file.");
        var options = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (name, values) in request)
        {
            if (name == "model") continue;
            if (values.Count != 1) throw new ProviderRequestException($"Specify {name} only once.");
            options.Add(name, JsonSerializer.SerializeToElement(values[0]));
        }
        await using var audio = file.OpenReadStream();
        var snapshot = await SubmitAsync(model, audio, file.ContentType, file.FileName, options, headers, ct);
        return InferenceJob.TranscriptResponse(snapshot, "json");
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = options is null ? new Dictionary<string, JsonElement>() : new(options, StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(language)) fields["language"] = JsonSerializer.SerializeToElement(language);
        var snapshot = await SubmitAsync(model, audio, mediaType, fileName, fields, headers, ct);
        var result = InferenceJob.Transcript(Id, model, language, snapshot);
        double? Seconds(JsonElement value, string name) => Property(value, name) is { ValueKind: JsonValueKind.Number } number
            && number.TryGetDouble(out var milliseconds) && double.IsFinite(milliseconds) ? milliseconds / 1000 : null;
        result.DurationInSeconds ??= Seconds(snapshot.Body, "duration_ms");
        if (Property(snapshot.Body, "segments").ValueKind == JsonValueKind.Array)
            result.Segments = Array(Property(snapshot.Body, "segments")).Select(segment => (segment, start: Seconds(segment, "start_ms"), end: Seconds(segment, "end_ms")))
                .Where(item => item.start is not null && item.end is not null)
                .Select(item => new TranscriptionSegment { Text = String(item.segment, "text") ?? "", StartSecond = item.start!.Value, EndSecond = item.end!.Value }).ToArray();
        return result;
    }

    private async Task<InferenceJob.Snapshot> SubmitAsync(string model, Stream audio, string mediaType, string fileName,
        Dictionary<string, JsonElement> fields, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("anymize file transcription requires klartext.");
        if (fields.TryGetValue("response_format", out var format) && format.ValueKind != JsonValueKind.Null && !format.ValueEquals("json"))
            throw new ProviderRequestException("Klartext supports the json response format.");
        if (fields.TryGetValue("stream", out var streaming) && ReadSwitch(streaming, "stream"))
            throw new ProviderRequestException("Klartext does not stream file transcription.");
        var anonymize = fields.TryGetValue("anonymize", out var anonymity) && ReadSwitch(anonymity, "anonymize");
        var synchronous = fields.TryGetValue("synchronous", out var sync) && ReadSwitch(sync, "synchronous");
        var mode = fields.TryGetValue("mode", out var kind) && kind.ValueKind == JsonValueKind.String ? kind.GetString() : "transcript";
        if (mode is not ("transcript" or "meeting")) throw new ProviderRequestException("Klartext mode must be transcript or meeting.");
        synchronous = synchronous && !anonymize && mode == "transcript";

        using var form = new MultipartFormDataContent();
        AddFile(form, "file", audio, mediaType, fileName);
        foreach (var name in RecognitionFields)
            if (fields.TryGetValue(name, out var value) && value.ValueKind != JsonValueKind.Null)
                form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);
        if (synchronous) form.Add(new StringContent(model), "model");
        else
        {
            form.Add(new StringContent(mode), "mode");
            if (anonymize) form.Add(new StringContent("true"), "anonymize");
        }

        using var client = CreateClient();
        var key = ApiKey();
        using var upload = CancellationTokenSource.CreateLinkedTokenSource(ct);
        upload.CancelAfter(TimeSpan.FromSeconds(120));
        client.Timeout = TimeSpan.FromSeconds(125);
        var path = synchronous ? "api/v1/audio/transcriptions" : Jobs;
        using var upstream = await SendAsync(client, HttpMethod.Post, path, form, "Bearer", key, headers, upload.Token);
        if (synchronous) return await InferenceJob.ReadAsync(upstream, upload.Token);
        if (upstream.StatusCode != HttpStatusCode.Accepted) throw new JsonException("Expected a Klartext transcription job.");
        var job = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, upload.Token);
        var id = String(job, "id") ?? String(job, "job_id");
        if (!Guid.TryParseExact(id, "D", out _)) throw new JsonException("Invalid Klartext job ID.");

        var final = await InferenceJob.WaitAsync(client, upstream, Id, key, headers, $"{Jobs}/{id}", "completed", TimeSpan.FromSeconds(2), ct,
            requireStatus: true, waitLimit: TimeSpan.FromMinutes(30), maximumInterval: TimeSpan.FromSeconds(30), failure: row =>
            {
                var code = String(row, "error_code");
                return new ProviderRequestException(code is "AUDIO_TOO_LONG" or "UPLOAD_INCOMPLETE" or "AUDIO_UNREADABLE" or "ASSEMBLY_FAILED"
                    ? $"Klartext transcription failed: {code}." : "Klartext transcription failed.", 502);
            });
        if (!anonymize) return final;
        if (Property(final.Body, "anonymization_applied").ValueKind != JsonValueKind.True || String(final.Body, "text") is null)
            throw new ProviderRequestException("Klartext did not confirm anonymization; no transcript was returned.", 502);

        // Never expose segments, original text, or free-form metadata from an anonymized job.
        var safe = new HashSet<string>(StringComparer.Ordinal) { "id", "job_id", "status", "mode", "text", "language", "words", "duration_ms",
            "anonymize", "anonymization_applied", "created_at", "credits_used" };
        return final with { Body = JsonSerializer.SerializeToElement(final.Body.EnumerateObject().Where(field => safe.Contains(field.Name))
            .ToDictionary(field => field.Name, field => field.Value)) };
    }
}
