using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.Core.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.Noiz;

internal sealed partial class NoizProvider
{
    private const int AudioInputLimit = 50 * 1024 * 1024;
    private static readonly HashSet<string> TranscriptionControls = new(StringComparer.OrdinalIgnoreCase)
    { "file", "model", "stream", "response_format", "timestamp_granularities", "timestamp_granularities[]" };

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Unknown Noiz transcription model.", 404);
        var (mime, extension) = mediaType.Split(';', 2)[0].Trim().ToLowerInvariant() switch
        {
            "audio/wav" or "audio/x-wav" or "audio/wave" => ("audio/wav", "wav"),
            "audio/mpeg" or "audio/mp3" => ("audio/mpeg", "mp3"),
            "audio/mp4" or "audio/m4a" or "audio/x-m4a" => ("audio/mp4", "m4a"),
            "audio/flac" or "audio/x-flac" => ("audio/flac", "flac"),
            "audio/ogg" => ("audio/ogg", "ogg"), "audio/aac" => ("audio/aac", "aac"), "audio/webm" => ("audio/webm", "webm"),
            _ => throw new ProviderRequestException("Unsupported Noiz transcription audio type.", 415)
        };
        var fields = Read(Id, options, TranscriptionControls);
        if (!string.IsNullOrWhiteSpace(language)) Set(fields, "language", language);
        var key = RequiredKey(credentials, Id);
        // Some chat adapters provide a non-seekable input; keep the same bound for every surface.
        using var buffer = new MemoryStream();
        var chunk = new byte[32 * 1024];
        while (await audio.ReadAsync(chunk, ct) is > 0 and var read)
        {
            if (buffer.Length + read > AudioInputLimit) throw new ProviderRequestException("Noiz transcription audio exceeds 50 MiB.", 413);
            buffer.Write(chunk, 0, read);
        }
        if (buffer.Length == 0) throw new ProviderRequestException("Noiz requires nonempty audio.");
        buffer.Position = 0;
        using var form = new MultipartFormDataContent();
        AddNativeFields(form, fields);
        AddFile(form, "file", buffer, mime, "audio." + extension);
        using var client = clients.CreateClient(Id);
        using var outbound = new HttpRequestMessage(HttpMethod.Post, Transcription) { Content = form };
        Authorize(outbound.Headers, key);
        NativeHttp.ApplyHeaders(outbound, headers);
        using var upstream = await NativeHttp.SendAsync(client, outbound, ct);
        var safe = SafeResult(await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct), key);
        var data = Data(safe);
        var segments = Array(Property(data, "segments")).Where(segment => !string.IsNullOrWhiteSpace(String(segment, "text")))
            .Select(segment =>
            {
                var start = Time(segment, "start") ?? 0;
                return new TranscriptionSegment { Text = String(segment, "text")!, StartSecond = start,
                    EndSecond = Math.Max(start, Time(segment, "end") ?? start) };
            }).ToArray();
        return new() { Text = String(data, "transcript") ?? throw new JsonException("Noiz returned no transcript."), Language = String(data, "language"),
            DurationInSeconds = Time(data, "duration"), Segments = segments, ProviderMetadata = Metadata(Id, data),
            Response = new() { Timestamp = DateTime.UtcNow, ModelId = model, Body = safe, Headers = NativeHttp.SafeResponseMetadataHeaders(upstream) } };
    }

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Files.GetFile("file") is not { Length: > 0 } file || request.Files.Count != 1)
            throw new ProviderRequestException("Noiz transcription requires one audio file.");
        var format = request["response_format"].ToString();
        var stream = string.Equals(request["stream"].ToString(), "true", StringComparison.OrdinalIgnoreCase);
        if (format is not ("" or "json" or "text" or "verbose_json") || stream && format is not ("" or "json"))
            throw new ProviderRequestException("Unsupported Noiz transcription response format.");
        var options = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (name, values) in request)
        {
            if (TranscriptionControls.Contains(name) || name.Equals("language", StringComparison.OrdinalIgnoreCase)) continue;
            if (name is Id or "providerOptions")
            {
                try { options[name] = JsonSerializer.Deserialize<JsonElement>(values.ToString(), Json); }
                catch (JsonException) { throw new ProviderRequestException($"'{name}' must be valid JSON."); }
            }
            else options[name] = values.Count > 1 ? JsonSerializer.SerializeToElement(values.ToArray(), Json) : JsonSerializer.SerializeToElement(values.ToString(), Json);
        }
        await using var audio = file.OpenReadStream();
        var result = await TranscribeAsync(model, audio, file.ContentType, file.FileName, request["language"].FirstOrDefault(), options, headers, ct);
        return new(HttpStatusCode.OK)
        {
            Content = stream ? new StringContent((result.Text.Length == 0 ? "" : Frame(new OpenAITranscriptionTextDelta { Delta = result.Text }))
                    + Frame(new OpenAITranscriptionTextDone { Text = result.Text }), Encoding.UTF8, "text/event-stream")
                : format == "text" ? new StringContent(result.Text, Encoding.UTF8, "text/plain")
                : format == "verbose_json" ? JsonContent.Create(new { text = result.Text, language = result.Language, duration = result.DurationInSeconds,
                    segments = result.Segments.Select((segment, id) => new { id, start = segment.StartSecond, end = segment.EndSecond, text = segment.Text }) }, options: Json)
                : JsonContent.Create(new { text = result.Text }, options: Json)
        };

        static string Frame<T>(T value) => $"data: {JsonSerializer.Serialize(value, Json)}\n\n";
    }

    private static double? Time(JsonElement value, string name) => Property(value, name) is { ValueKind: JsonValueKind.Number } number
        && number.TryGetDouble(out var time) && double.IsFinite(time) ? time : null;
}
