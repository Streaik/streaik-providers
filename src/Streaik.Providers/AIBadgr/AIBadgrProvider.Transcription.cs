using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class AIBadgrProvider
{
    private static readonly HashSet<string> TranscriptionFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "file", "stream", "response_format" };

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var form = TranscriptionForm(model);
        form.Add(new StringContent("verbose_json"), "response_format");
        var native = NativeMediaOptions.Read(Id, options, TranscriptionFields);
        if (!string.IsNullOrWhiteSpace(language)) native["language"] = JsonSerializer.SerializeToElement(language);
        AddOptions(form, native);
        AddFile(form, "file", audio, mediaType, fileName);
        using var response = await PostAudioAsync("audio/transcriptions", form, false, headers, ct);
        var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var segments = Segments(body);
        return new()
        {
            Text = TranscriptText(body, segments), Segments = segments, Language = String(body, "language"),
            DurationInSeconds = Time(body, "duration"), ProviderMetadata = NativeMediaOptions.Metadata(Id, body),
            Response = new() { ModelId = model, Timestamp = DateTime.UtcNow, Body = body, Headers = NativeHttp.SafeResponseMetadataHeaders(response) }
        };
    }

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var file = request.Files.GetFile("file") ?? throw new ProviderRequestException("'file' is required.");
        using var form = TranscriptionForm(model);
        foreach (var (name, values) in request)
            if (!name.Equals("model", StringComparison.OrdinalIgnoreCase) && !name.Equals("file", StringComparison.OrdinalIgnoreCase))
                foreach (var value in values) form.Add(new StringContent(value ?? ""), name);
        AddFile(form, "file", file);
        return await PostAudioAsync("audio/transcriptions", form, string.Equals(request["stream"], "true", StringComparison.OrdinalIgnoreCase), headers, ct);
    }

    public async IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var (ext, media) = request.InputAudioFormat?.Type?.ToLowerInvariant() switch
        {
            "mp3" or "audio/mp3" or "audio/mpeg" => ("mp3", "audio/mpeg"),
            "wav" or "audio/wav" or "audio/x-wav" => ("wav", "audio/wav"),
            "webm" or "audio/webm" => ("webm", "audio/webm"),
            "flac" or "audio/flac" => ("flac", "audio/flac"),
            "mp4" or "m4a" or "audio/mp4" or "audio/m4a" or "audio/x-m4a" => ("m4a", "audio/mp4"),
            "mpeg" or "mpga" => ("mpeg", "audio/mpeg"),
            "ogg" or "audio/ogg" => ("ogg", "audio/ogg"),
            _ => throw new ProviderRequestException("Unsupported AI Badgr transcription input format.", 415)
        };
        var data = request.Audio;
        if (data?.StartsWith("data:", StringComparison.OrdinalIgnoreCase) == true && data.IndexOf(',') is >= 0 and var comma)
            data = data[(comma + 1)..];
        byte[] bytes;
        try { bytes = Convert.FromBase64String(data ?? ""); }
        catch (FormatException) { throw new ProviderRequestException("Invalid base64 audio."); }
        if (bytes.Length is 0 or > 25 * 1024 * 1024) throw new ProviderRequestException("Invalid audio length.", 413);

        using var form = TranscriptionForm(request.Model);
        form.Add(new StringContent("true"), "stream");
        AddOptions(form, NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, TranscriptionFields));
        AddFile(form, "file", new MemoryStream(bytes, writable: false), media, $"audio.{ext}");
        using var response = await PostAudioAsync("audio/transcriptions", form, true, headers, ct);
        yield return new TranscriptionStreamStartPart();
        yield return new TranscriptionResponseMetadataPart
            { ModelId = request.Model, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(response) };

        if (response.Content.Headers.ContentType?.MediaType != "text/event-stream")
        {
            // Some upstream models return a completed JSON transcript even when asked to stream.
            var json = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
            var finish = Finish(json, fallback: null);
            if (request.IncludeRawChunks == true) yield return new TranscriptionRawPart { RawValue = json };
            if (finish.Text.Length > 0) yield return new TranscriptionDeltaPart { Delta = finish.Text };
            yield return finish;
            yield break;
        }

        var transcript = new StringBuilder();
        await foreach (var frame in NativeHttp.ReadSseAsync<JsonElement>(response, Json,
            part => String(part, "type") is "transcript.text.done" or "error", ct))
        {
            if (request.IncludeRawChunks == true) yield return new TranscriptionRawPart { RawValue = frame };
            switch (String(frame, "type"))
            {
                case "transcript.text.delta" when String(frame, "delta") is { Length: > 0 } delta:
                    transcript.Append(delta);
                    yield return new TranscriptionDeltaPart { Delta = delta, ProviderMetadata = NativeMediaOptions.Metadata(Id, frame) };
                    break;
                case "transcript.text.done":
                    yield return Finish(frame, transcript.ToString());
                    yield break;
                case "error": throw new IOException("AI Badgr transcription stream failed.");
            }
        }
        throw new IOException("AI Badgr transcription stream ended without completion.");
    }

    private static MultipartFormDataContent TranscriptionForm(string model)
    {
        var form = new MultipartFormDataContent();
        form.Add(new StringContent(model), "model");
        return form;
    }

    private static void AddOptions(MultipartFormDataContent form, Dictionary<string, JsonElement> options)
    {
        foreach (var (key, value) in options)
            form.Add(new StringContent(ReadStringValue(value) ?? value.GetRawText()), key);
    }

    private static TranscriptionFinishPart Finish(JsonElement body, string? fallback)
    {
        var segments = Segments(body);
        return new()
        {
            Text = TranscriptText(body, segments, fallback), Segments = segments, Language = String(body, "language"),
            DurationInSeconds = Time(body, "duration"), ProviderMetadata = NativeMediaOptions.Metadata(Id, body),
            Usage = Property(body, "usage") is { ValueKind: JsonValueKind.Object } usage
                ? usage.Deserialize<Dictionary<string, JsonElement>>(Json) : null
        };
    }

    private static TranscriptionSegment[] Segments(JsonElement body) => [.. Array(Property(body, "segments")).Select(segment => new TranscriptionSegment
    {
        Text = String(segment, "text") ?? "", StartSecond = Time(segment, "start") ?? 0, EndSecond = Time(segment, "end") ?? 0
    })];

    private static string TranscriptText(JsonElement body, TranscriptionSegment[] segments, string? fallback = null)
        => String(body, "text") ?? (segments.Length > 0 ? string.Join(' ', segments.Select(segment => segment.Text)) : fallback)
            ?? throw new JsonException("AI Badgr did not return a transcript.");

    private static double? Time(JsonElement body, string key)
        => Property(body, key) is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out var number) && double.IsFinite(number)
            ? number : null;
}
