using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Http;
using Streaik.ChatCompletions.Models;
using Streaik.Core.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Interfaze;

internal sealed partial class InterfazeProvider : ITranscriptionProvider, IStreamingTranscriptionProvider, INativeAudioTranscriptionProvider
{
    private static readonly HashSet<string> TranscriptionControls = new(StringComparer.OrdinalIgnoreCase) { "model", "audio", "file", "messages", "stream", "response_format" };

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => await TranscribeFileAsync(model, await BoundedBase64Async(audio, AudioLimit, ct), AudioMime(mediaType), fileName, language, options, ct);

    private async Task<TranscriptionResponse> TranscribeFileAsync(string model, string data, string mime, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, CancellationToken ct)
    {
        var fields = NativeMediaOptions.Read(Id, options, TranscriptionControls);
        var word = WordTimestamps(fields);
        var instruction = "Transcribe the audio file.";
        if (!string.IsNullOrWhiteSpace(language ?? TextOption(fields, "language"))) instruction += $" The spoken language is {language ?? TextOption(fields, "language")}.";
        if (TextOption(fields, "prompt") is { Length: > 0 } prompt) instruction += $" Additional transcription instructions: {prompt}";
        if (word) instruction += " Transcribe by word, with a timestamp for every word.";
        double? temperature = null;
        if (fields.TryGetValue("temperature", out var temp) && temp.ValueKind != JsonValueKind.Null)
        {
            if (!double.TryParse(temp.ValueKind == JsonValueKind.String ? temp.GetString() : temp.GetRawText(), NumberStyles.Float,
                CultureInfo.InvariantCulture, out var parsed) || !double.IsFinite(parsed)) throw new ProviderRequestException("Invalid Interfaze temperature.");
            temperature = parsed;
        }
        var request = new ChatCompletionOptions { Model = model, Stream = false, Temperature = temperature, Messages =
            [new() { Role = "system", Content = JsonSerializer.SerializeToElement("<task>speech_to_text</task>") },
             new() { Role = "user", Content = JsonSerializer.SerializeToElement(new JsonArray(new JsonObject { ["type"] = "text", ["text"] = instruction },
                AudioFile(data, mime, string.IsNullOrWhiteSpace(fileName) ? "audio." + mime[6..] : Path.GetFileName(fileName))), Json) }] };
        var key = ApiKey();
        using var client = CreateClient();
        using var outbound = new HttpRequestMessage(HttpMethod.Post, ChatEndpointPath) { Content = System.Net.Http.Json.JsonContent.Create(request, options: Json) };
        outbound.Headers.Authorization = new("Bearer", key);
        using var upstream = await NativeHttp.SendAsync(client, outbound, ct);
        var body = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        var taskText = Array(Property(body, "choices")).Select(choice => String(Property(choice, "message"), "content"))
            .FirstOrDefault(text => !string.IsNullOrWhiteSpace(text)) ?? throw new JsonException("Interfaze did not return a transcription task result.");
        using var task = JsonDocument.Parse(taskText);
        if (String(task.RootElement, "name") != "speech_to_text") throw new JsonException("Interfaze returned an unexpected task result.");
        var result = Property(task.RootElement, "result");
        var warnings = fields.Keys.Where(name => name is not ("language" or "prompt" or "temperature" or "timestamp_granularities" or "timestamp_granularities[]"))
            .Select(name => (object)new { type = "unsupported", feature = name }).ToList();
        var segments = new List<TranscriptionSegment>();
        foreach (var chunk in Array(Property(result, "chunks")))
        {
            var timestamps = Property(chunk, "timestamp");
            if (timestamps.ValueKind != JsonValueKind.Array || timestamps.GetArrayLength() != 2 || Number(timestamps[0]) is not { } start
                || Number(timestamps[1]) is not { } end || start < 0 || end < start)
            {
                warnings.Add(new { type = "other", message = "A transcription chunk has incomplete or invalid timestamps; see provider metadata." });
                continue;
            }
            segments.Add(new() { Text = String(chunk, "text") ?? "", StartSecond = start, EndSecond = end });
        }
        // Keep the parsed native result as well as the original chat envelope (content is a JSON string).
        var safe = NativeMediaOptions.SafeResult(body, key);
        var metadata = safe.Deserialize<Dictionary<string, JsonElement>>(Json)!;
        metadata.TryAdd("transcription_result", NativeMediaOptions.SafeResult(result, key));
        var raw = JsonSerializer.SerializeToElement(metadata, Json);
        return new() { Text = String(result, "text") ?? throw new JsonException("Interfaze returned no transcript."), Language = String(result, "language"),
            DurationInSeconds = Number(Property(result, "duration")), Segments = segments, Warnings = warnings,
            ProviderMetadata = NativeMediaOptions.Metadata(Id, raw), Response = new() { Body = raw, ModelId = String(body, "model") ?? model,
                Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(upstream) } };
    }

    public async IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var mime = AudioMime(request.InputAudioFormat?.Type ?? throw new ProviderRequestException("Interfaze requires an input audio format."));
        var result = await TranscribeFileAsync(request.Model, request.Audio, mime, "audio." + mime[6..], null, request.ProviderOptions, ct);
        yield return new TranscriptionStreamStartPart { Warnings = result.Warnings };
        yield return new TranscriptionResponseMetadataPart { Timestamp = result.Response!.Timestamp, ModelId = result.Response.ModelId,
            Body = result.Response.Body, Headers = result.Response.Headers };
        if (request.IncludeRawChunks == true) yield return new TranscriptionRawPart { RawValue = result.Response.Body };
        if (result.Text.Length > 0) yield return new TranscriptionDeltaPart { Delta = result.Text };
        yield return new TranscriptionFinalPart { Text = result.Text, ProviderMetadata = result.ProviderMetadata };
        yield return new TranscriptionFinishPart { Text = result.Text, Language = result.Language, Segments = result.Segments,
            DurationInSeconds = result.DurationInSeconds, ProviderMetadata = result.ProviderMetadata };
    }

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection form, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var file = form.Files.GetFile("file") ?? throw new ProviderRequestException("Interfaze requires an audio file.");
        var format = form["response_format"].ToString();
        var stream = form["stream"].ToString().Equals("true", StringComparison.OrdinalIgnoreCase);
        if (format is not ("" or "json" or "verbose_json" or "text" or "srt" or "vtt") || (stream && format is not ("" or "json")))
            throw new ProviderRequestException("Unsupported Interfaze transcription format.");
        var options = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (name, value) in form)
        {
            if (TranscriptionControls.Contains(name)) continue;
            if (name is "timestamp_granularities" or "timestamp_granularities[]") options[name] = JsonSerializer.SerializeToElement(value.ToArray());
            else if (name is Id or "providerOptions")
            {
                try { options[name] = JsonSerializer.Deserialize<JsonElement>(value.ToString()); }
                catch (JsonException) { throw new ProviderRequestException($"Invalid Interfaze field '{name}'."); }
            }
            else options[name] = JsonSerializer.SerializeToElement(value.ToString());
        }
        await using var audio = file.OpenReadStream();
        var result = await TranscribeAsync(model, audio, file.ContentType, file.FileName, null, options, headers, ct);
        if (stream)
            return Reply((result.Text.Length == 0 ? "" : Event(new OpenAITranscriptionTextDelta { Delta = result.Text }))
                + Event(new OpenAITranscriptionTextDone { Text = result.Text }), "text/event-stream");
        if (format == "text") return Reply(result.Text, "text/plain");
        if (format is "srt" or "vtt") return Reply(Subtitles(result.Segments, format == "vtt"), format == "vtt" ? "text/vtt" : "text/plain");
        if (format != "verbose_json") return Reply(JsonSerializer.Serialize(new { text = result.Text, providerMetadata = result.ProviderMetadata }, Json), "application/json");
        var words = WordTimestamps(NativeMediaOptions.Read(Id, options, TranscriptionControls));
        return Reply(JsonSerializer.Serialize(new { task = "transcribe", text = result.Text, language = result.Language ?? "",
            duration = result.DurationInSeconds ?? result.Segments.LastOrDefault()?.EndSecond ?? 0,
            segments = result.Segments.Select((part, id) => new { id, start = part.StartSecond, end = part.EndSecond, text = part.Text }),
            words = words ? result.Segments.Select(part => new { word = part.Text, start = part.StartSecond, end = part.EndSecond }) : null,
            providerMetadata = result.ProviderMetadata }, Json), "application/json");
    }

    private static string Subtitles(IEnumerable<TranscriptionSegment> segments, bool vtt)
    {
        var text = new StringBuilder(vtt ? "WEBVTT\n\n" : "");
        var index = 0;
        foreach (var part in segments)
        {
            if (!vtt) text.Append(++index).Append('\n');
            text.Append(Time(part.StartSecond)).Append(" --> ").Append(Time(part.EndSecond)).Append('\n').Append(part.Text).Append("\n\n");
        }
        return text.ToString();

        string Time(double seconds)
        {
            var time = TimeSpan.FromSeconds(seconds);
            return $"{(int)time.TotalHours:D2}:{time.Minutes:D2}:{time.Seconds:D2}{(vtt ? '.' : ',')}{time.Milliseconds:D3}";
        }
    }

    private static bool WordTimestamps(Dictionary<string, JsonElement> fields) => new[] { "timestamp_granularities", "timestamp_granularities[]" }
        .Any(name => Array(fields.GetValueOrDefault(name)).Any(value => value.ValueKind == JsonValueKind.String && value.ValueEquals("word")));
    private static string? TextOption(Dictionary<string, JsonElement> fields, string name) => fields.GetValueOrDefault(name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    private static float? Number(JsonElement node) => node.ValueKind == JsonValueKind.Number && node.TryGetSingle(out var number) && float.IsFinite(number) ? number : null;
    private static HttpResponseMessage Reply(string value, string mime) => new(HttpStatusCode.OK) { Content = new StringContent(value, Encoding.UTF8, mime) };
    private static string Event<T>(T value) => $"data: {JsonSerializer.Serialize(value, Json)}\n\n";
}
