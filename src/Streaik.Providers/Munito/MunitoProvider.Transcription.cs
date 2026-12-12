using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.Core.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.Munito;

internal sealed partial class MunitoProvider : ITranscriptionProvider, INativeAudioTranscriptionProvider
{
    private const int MaxAudio = 25 * 1024 * 1024;
    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".wav", ".mp3", ".flac", ".ogg", ".webm", ".mp4", ".m4a" };
    private static readonly HashSet<string> TranscriptControls = new(StringComparer.OrdinalIgnoreCase) { "model", "file", "stream" };

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var file = request.Files.GetFile("file") ?? throw new ProviderRequestException("An audio file is required.");
        if (file.Length > MaxAudio) throw new ProviderRequestException("Munito audio must be at most 25 MB.", 413);
        var stream = request["stream"].ToString() switch
        {
            "true" => true, "" or "false" => false, _ => throw new ProviderRequestException("stream must be true or false.")
        };
        var supplied = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (name, value) in request)
        {
            if (TranscriptControls.Contains(name)) continue;
            if (value.Count != 1) throw new ProviderRequestException("Munito transcription fields must not be repeated.");
            supplied[name] = name is "providerOptions" or Id ? ReadMultipartOptions(value.ToString()) : JsonSerializer.SerializeToElement(value.ToString());
        }
        var fields = Read(Id, supplied, TranscriptControls);
        await using var audio = file.OpenReadStream();
        var response = await SendTranscriptionAsync(model, audio, file.ContentType, file.FileName, fields, headers, ct);
        if (!stream) return response;
        using (response)
        {
            var (text, _) = await TranscriptAsync(response, fields, ct);
            var frames = (text.Length == 0 ? "" : Frame(new OpenAITranscriptionTextDelta { Delta = text }))
                + Frame(new OpenAITranscriptionTextDone { Text = text });
            return new(System.Net.HttpStatusCode.OK) { Content = new StringContent(frames, Encoding.UTF8, "text/event-stream") };
        }

        static string Frame<T>(T part) => $"data: {JsonSerializer.Serialize(part, Json)}\n\n";
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = Read(Id, options, TranscriptControls);
        if (!string.IsNullOrEmpty(language)) Set(fields, "language", language);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        while (await audio.ReadAsync(chunk, ct) is var length && length > 0)
        {
            if (buffer.Length + length > MaxAudio) throw new ProviderRequestException("Munito audio must be at most 25 MB.", 413);
            buffer.Write(chunk, 0, length);
        }
        if (buffer.Length == 0) throw new ProviderRequestException("An audio file is required.");
        buffer.Position = 0;
        using var response = await SendTranscriptionAsync(model, buffer, mediaType, fileName, fields, headers, ct);
        var (text, raw) = await TranscriptAsync(response, fields, ct);
        var safe = SafeResult(raw, ApiKey());
        return new() { Text = text, Segments = [], ProviderMetadata = Metadata(Id, safe), Response = new()
            { ModelId = model, Body = safe, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(response) } };
    }

    private async Task<HttpResponseMessage> SendTranscriptionAsync(string model, Stream audio, string mediaType, string fileName,
        Dictionary<string, JsonElement> fields, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (Path.GetExtension(fileName) is { Length: > 0 } ext && !AudioExtensions.Contains(ext))
            throw new ProviderRequestException("Munito supports wav, mp3, flac, ogg, webm, mp4 and m4a audio.");
        var endpoint = Endpoint(fields, "audio/transcriptions");
        if (fields.TryGetValue("response_format", out var format) && (format.ValueKind != JsonValueKind.String || format.GetString() is not ("json" or "text")))
            throw new ProviderRequestException("Munito transcription supports json and text only.");
        if (fields.TryGetValue("prompt", out var prompt) && (prompt.ValueKind != JsonValueKind.String || prompt.GetString()!.Length > 2000))
            throw new ProviderRequestException("Munito transcription prompts must be at most 2000 characters.");
        if (fields.TryGetValue("temperature", out var temp) && (!double.TryParse(Field(temp), NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            || !double.IsFinite(number) || number is < 0 or > 1))
            throw new ProviderRequestException("Munito transcription temperature must be between 0 and 1.");
        if (fields.Keys.Any(field => field is "timestamp_granularities" or "timestamp_granularities[]" or "include" or "include[]"
            or "chunking_strategy" or "known_speaker_names" or "known_speaker_references"))
            throw new ProviderRequestException("Munito does not support timestamp, chunking or known-speaker options.");

        using var form = new MultipartFormDataContent();
        var content = new StreamContent(audio);
        content.Headers.ContentType = MediaTypeHeaderValue.TryParse(mediaType, out var mime) ? mime : new("application/octet-stream");
        form.Add(content, "file", Path.GetFileName(fileName));
        form.Add(new StringContent(model), "model");
        foreach (var (name, value) in fields)
            if (value.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)) form.Add(new StringContent(Field(value)), name);
        using var client = CreateClient();
        var response = await SendAsync(client, HttpMethod.Post, endpoint, form, "Bearer", ApiKey(), headers, ct);
        if (response.Content.Headers.ContentType?.MediaType is null or "application/octet-stream")
            response.Content.Headers.ContentType = new(PlainText(fields) ? "text/plain" : "application/json");
        return response;
    }

    private static async Task<(string Text, JsonElement Body)> TranscriptAsync(HttpResponseMessage response,
        Dictionary<string, JsonElement> fields, CancellationToken ct)
    {
        if (PlainText(fields) || response.Content.Headers.ContentType?.MediaType == "text/plain")
        {
            var text = await response.Content.ReadAsStringAsync(ct);
            return (text, JsonSerializer.SerializeToElement(text));
        }
        var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        return (String(body, "text") ?? throw new JsonException("Munito omitted transcription text."), body);
    }

    private static bool PlainText(Dictionary<string, JsonElement> fields) => fields.TryGetValue("response_format", out var format) && format.ValueEquals("text");
    private static string Field(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();
    private static JsonElement ReadMultipartOptions(string value)
    {
        try { return JsonSerializer.Deserialize<JsonElement>(value); }
        catch (JsonException) { throw new ProviderRequestException("Munito multipart provider options must be valid JSON."); }
    }
}
