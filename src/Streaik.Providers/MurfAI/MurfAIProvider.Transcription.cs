using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class MurfAIProvider
{
    private static readonly HashSet<string> TranscriptionControls = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "model_id", "file", "stream", "response_format", "timestamp_granularities", "timestamp_granularities[]", "language"
    };

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model))
            throw new ProviderRequestException("Murf AI transcription supports finch_indic_1.0 or finch_global_1.0.", 422);

        var fields = Read(Id, options, TranscriptionControls);
        if (!fields.ContainsKey("language_code") && !string.IsNullOrWhiteSpace(language))
            Set(fields, "language_code", language);
        Set(fields, "model", model);

        using var form = new MultipartFormDataContent();
        AddFields(form, ToObject(fields));
        AddFile(form, "file", audio, mediaType, fileName);

        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(TranscriptionClient(model));
        using var request = new HttpRequestMessage(HttpMethod.Post, "transcription/speech-to-text") { Content = form };
        request.Headers.Add("api-key", key);
        NativeHttp.ApplyHeaders(request, headers);
        using var response = await NativeHttp.SendAsync(client, request, ct);
        var submitted = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var safeHeaders = HttpSpeechAudio.Headers(response, key);

        var completed = await AwaitResultAsync(client, submitted, headers, key, ct);
        var transcript = Property(completed, "result") is { ValueKind: JsonValueKind.Object } result ? result : completed;
        var text = String(transcript, "text") ?? string.Empty;
        var metadata = HttpFileTranscription.Metadata(Id, SafeResult(JsonSerializer.SerializeToElement(new { submission = submitted, result = completed }, Json), key), safeHeaders);
        var warnings = Array(Property(completed, "warnings")).Select(item => new
        {
            type = "other",
            message = String(item, "message") ?? String(item, "code") ?? "Murf AI returned a transcription warning."
        }).Cast<object>().ToArray();

        return new()
        {
            Text = text,
            Language = String(transcript, "language_code"),
            DurationInSeconds = Number(transcript, "audio_duration_secs"),
            Segments = Segments(transcript).ToArray(),
            Warnings = warnings,
            ProviderMetadata = metadata,
            Response = new() { ModelId = model, Timestamp = DateTime.UtcNow, Body = completed, Headers = safeHeaders }
        };
    }

    private static IEnumerable<TranscriptionSegment> Segments(JsonElement transcript)
    {
        if (Property(transcript, "utterances").ValueKind == JsonValueKind.Array)
        {
            foreach (var segment in HttpFileTranscription.Timings(transcript, "utterances", "text")) yield return segment;
            yield break;
        }

        foreach (var word in Array(Property(transcript, "words")))
            if (String(word, "text") is { } text && !string.IsNullOrWhiteSpace(text)
                && Number(word, "start") is { } start && Number(word, "end") is { } end)
                yield return new() { Text = text, StartSecond = start, EndSecond = end };
    }

    private async Task<JsonElement> AwaitResultAsync(HttpClient client, JsonElement initial, IReadOnlyDictionary<string, string> headers,
        string key, CancellationToken ct)
    {
        if (String(initial, "text") is not null) return initial;
        var status = String(initial, "status")?.ToLowerInvariant();
        if (status is null && String(initial, "transcription_id") is null) return initial;
        if (status is "completed" && Property(initial, "result").ValueKind == JsonValueKind.Object) return initial;
        if (status is "failed") throw new ProviderRequestException(ErrorMessage(initial), 502);
        var id = String(initial, "transcription_id");
        if (!ValidTranscriptionId(id))
            throw new JsonException("Murf AI did not return a valid transcription ID for polling.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(8));
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), timeout.Token);
                using var request = new HttpRequestMessage(HttpMethod.Get, "transcription/speech-to-text/transcripts/" + Uri.EscapeDataString(id!));
                request.Headers.Add("api-key", key);
                NativeHttp.ApplyHeaders(request, headers);
                using var response = await NativeHttp.SendAsync(client, request, timeout.Token);
                var polled = await NativeHttp.ReadAsync<JsonElement>(response, Json, timeout.Token);
                status = String(polled, "status")?.ToLowerInvariant();
                if (status is "completed") return polled;
                if (status is "failed") throw new ProviderRequestException(ErrorMessage(polled), 502);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested)
        { throw new ProviderRequestException("Murf AI transcription polling timed out.", 504); }
    }

    private static string TranscriptionClient(string model) => model switch
    {
        FinchIndic => FinchIndicClient,
        FinchGlobal => FinchGlobalClient,
        _ => throw new ProviderRequestException("Unsupported Murf AI transcription model.", 422)
    };

    private static bool ValidTranscriptionId(string? id) => id is { Length: > 0 and <= 256 }
        && id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_');

    private static string ErrorMessage(JsonElement body)
        => String(Property(body, "error"), "message") ?? ProviderErrorText.Message(body) ?? "Murf AI transcription failed.";

    private static double? Number(JsonElement body, string name)
        => Property(body, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out var number) && double.IsFinite(number)
            ? number : null;
}
