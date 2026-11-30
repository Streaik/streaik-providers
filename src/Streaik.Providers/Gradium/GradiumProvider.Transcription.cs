using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.Core.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class GradiumProvider
{
    private static readonly HashSet<string> TranscriptionFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "audio", "file", "input_format", "response_format", "stream", "chunking_strategy", "include[]", "include",
          "known_speaker_names[]", "known_speaker_names", "known_speaker_references[]", "known_speaker_references" };

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Select the Gradium default transcription model.");
        var (contentType, inputFormat) = mediaType.Split(';', 2)[0].Trim().ToLowerInvariant() switch
        {
            "audio/wav" or "audio/wave" or "audio/x-wav" => ("audio/wav", "wav"),
            "audio/pcm" or "audio/l16" => ("audio/pcm", "pcm"),
            "audio/ogg" => ("audio/ogg", "opus"),
            "audio/opus" => ("audio/opus", "opus"),
            _ => throw new ProviderRequestException("Gradium requires WAV, PCM, Ogg, or Opus audio.", 422)
        };
        var config = NativeMediaOptions.Read(Id, options, TranscriptionFields);
        // Gradium receives configuration as raw JSON in the query, not multipart form fields.
        if (config.Remove("json_config", out var nested))
        {
            if (nested.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("Gradium json_config must be an object.");
            foreach (var property in nested.EnumerateObject()) config.TryAdd(property.Name, property.Value);
        }
        language = string.IsNullOrWhiteSpace(language) ? TakeString(config, "language") : language;
        config.Remove("language");
        language = string.IsNullOrWhiteSpace(language) ? null : language.Trim();
        if (language is not null) config["language"] = JsonSerializer.SerializeToElement(language);
        if (config.Remove("temperature", out var temperature) && temperature.ValueKind != JsonValueKind.Null)
        {
            if (temperature.ValueKind != JsonValueKind.Number || !temperature.TryGetDouble(out var number) || number is < 0 or > 1)
                throw new ProviderRequestException("Gradium transcription temperature must be between 0 and 1.");
            config["temp"] = temperature;
        }
        var path = $"api/post/speech/asr?model={DefaultModel}&input_format={inputFormat}";
        if (config.Count != 0) path += "&json_config=" + Uri.EscapeDataString(JsonSerializer.Serialize(config, Json));

        using var client = clients.CreateClient(Id);
        using var content = new StreamContent(audio);
        content.Headers.ContentType = new(contentType);
        using var response = await PostAsync(client, path, content, "application/x-ndjson", headers, ct);
        var events = new List<JsonElement>();
        var text = new StringBuilder();
        var segments = new List<TranscriptionSegment>();
        TranscriptionSegment? pending = null;
        await foreach (var frame in ReadEventsAsync(response, ct))
        {
            events.Add(frame);
            switch (String(frame, "type"))
            {
                case "text":
                    var chunk = String(frame, "text") ?? string.Empty;
                    text.Append(chunk);
                    var start = Time(frame, "start_s") ?? 0;
                    pending = new() { Text = chunk, StartSecond = start, EndSecond = start };
                    segments.Add(pending);
                    break;
                case "end_text" when pending is not null:
                    pending.EndSecond = Time(frame, "stop_s") ?? pending.StartSecond;
                    pending = null;
                    break;
                case "error": throw new IOException("Gradium transcription failed: " + (String(frame, "message") ?? "unknown error"));
                // Non-transcript events remain available in providerMetadata and the raw response body.
            }
        }
        return new()
        {
            Text = text.ToString(), Language = language, Segments = segments,
            DurationInSeconds = segments.Count == 0 ? null : segments.Max(segment => segment.EndSecond),
            ProviderMetadata = NativeMediaOptions.Metadata(Id, new { model = DefaultModel, input_format = inputFormat, json_config = config, events }),
            Response = new() { ModelId = model, Timestamp = DateTime.UtcNow, Headers = SafeHeaders(response), Body = JsonSerializer.SerializeToElement(events, Json) }
        };
    }

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var file = request.Files.GetFile("file") ?? throw new ProviderRequestException("Gradium requires an audio file.");
        var format = request["response_format"].ToString().Trim().ToLowerInvariant();
        var streaming = string.Equals(request["stream"], "true", StringComparison.OrdinalIgnoreCase);
        if (format is not ("" or "json" or "text" or "verbose_json") || streaming && format is not ("" or "json"))
            throw new ProviderRequestException("Gradium supports JSON, text, and verbose JSON transcription, or streaming JSON.");
        if (request.Keys.Any(name => name is "chunking_strategy" or "include[]" or "include" or "known_speaker_names[]"
            or "known_speaker_names" or "known_speaker_references[]" or "known_speaker_references"))
            throw new ProviderRequestException("Gradium does not support chunking or speaker controls in transcription.");

        var options = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (name, value) in request)
        {
            if (TranscriptionFields.Contains(name)) continue;
            if (name is Id or "providerOptions" or "json_config")
            {
                try { options[name] = JsonSerializer.Deserialize<JsonElement>(value.ToString()); }
                catch (JsonException) { throw new ProviderRequestException($"Gradium {name} must be valid JSON."); }
            }
            else if (name == "temperature")
            {
                if (!double.TryParse(value.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number))
                    throw new ProviderRequestException("Gradium transcription temperature must be numeric.");
                options[name] = JsonSerializer.SerializeToElement(number);
            }
            else if (name is "timestamp_granularities[]" or "timestamp_granularities")
                options["timestamp_granularities"] = JsonSerializer.SerializeToElement(value.ToArray());
            else options[name] = JsonSerializer.SerializeToElement(value.ToString());
        }
        await using var audio = file.OpenReadStream();
        var result = await TranscribeAsync(model, audio, file.ContentType, file.FileName, request["language"], options, headers, ct);
        HttpContent content;
        if (streaming)
        {
            var delta = string.IsNullOrEmpty(result.Text) ? "" : $"data: {JsonSerializer.Serialize(new OpenAITranscriptionTextDelta { Delta = result.Text }, Json)}\n\n";
            var done = JsonSerializer.Serialize(new OpenAITranscriptionTextDone { Text = result.Text }, Json);
            content = new StringContent($"{delta}data: {done}\n\n", Encoding.UTF8, "text/event-stream");
        }
        else content = format switch
        {
            "text" => new StringContent(result.Text, Encoding.UTF8, "text/plain"),
            "verbose_json" => JsonContent.Create(new { task = "transcribe", text = result.Text, duration = result.DurationInSeconds,
                language = result.Language, segments = result.Segments.Select((segment, index) => new { id = index,
                    start = segment.StartSecond, end = segment.EndSecond, text = segment.Text }) }, options: Json),
            _ => JsonContent.Create(new OpenAITranscriptionResponse { Text = result.Text }, options: Json)
        };
        return new(HttpStatusCode.OK) { Content = content };
    }

    private static float? Time(JsonElement frame, string name)
        => Property(frame, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetSingle(out var time) && float.IsFinite(time) ? time : null;
}
