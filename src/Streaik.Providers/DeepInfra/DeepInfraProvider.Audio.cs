using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.DeepInfra;

internal sealed partial class DeepInfraProvider : ISpeechProvider, ITranscriptionProvider, INativeAudioTranscriptionProvider, IStreamingTranscriptionProvider
{
    private readonly CompatibleTranscriptionEndpoints _transcriptions = new(clients, credentials, Id);
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase) { "model", "input", "stream", "stream_format" };
    private static readonly HashSet<string> TranscriptionControls = new(StringComparer.OrdinalIgnoreCase) { "model", "file", "audio", "stream" };

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = MediaPayload(request, SpeechControls);
        var stream = request.StreamFormat == "sse";
        NativeMediaOptions.Set(payload, "stream_format", stream ? "sse" : "audio");
        using var client = CreateClient();
        if (stream)
        {
            // Native OpenAI speech already speaks SSE, including usage and provider-specific event fields.
            using var message = new HttpRequestMessage(HttpMethod.Post, "v1/audio/speech") { Content = JsonContent.Create(payload, options: Json) };
            Bearer(ApiKey())(message.Headers);
            message.Headers.Accept.ParseAdd("text/event-stream");
            NativeHttp.ApplyHeaders(message, headers);
            return await NativeHttp.SendAsync(client, message, ct);
        }
        using var upstream = await SendAsync(client, HttpMethod.Post, "v1/audio/speech", JsonContent.Create(payload, options: Json), "Bearer", ApiKey(), headers, ct);
        var metadata = NativeMediaOptions.Metadata(Id, new { headers = NativeHttp.SafeResponseMetadataHeaders(upstream) });
        var content = upstream.Content;
        upstream.Content = null;
        return new SpeechProviderResponse(content, metadata);
    }

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _transcriptions.NativeAsync(model, request, headers, ct, emulateStreaming: true);

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = NativeMediaOptions.Read(Id, options, TranscriptionControls);
        if (!string.IsNullOrWhiteSpace(language)) NativeMediaOptions.Set(payload, "language", language);
        using var form = new MultipartFormDataContent();
        foreach (var (name, value) in payload)
        {
            if (string.Equals(name, "chunk_length_s", StringComparison.OrdinalIgnoreCase) && value.ValueKind == JsonValueKind.Number
                && value.TryGetInt32(out var length) && length <= 0) throw new ProviderRequestException("chunk_length_s must be positive.");
            if (name is "task" or "initial_prompt" or "language" or "temperature" or "chunk_level" or "chunk_length_s"
                && (value.ValueKind == JsonValueKind.Null || value.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(value.GetString()))) continue;
            form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);
        }
        AddFile(form, "audio", audio, mediaType, fileName);
        using var client = CreateClient();
        using var upstream = await SendAsync(client, HttpMethod.Post, InferencePath(model), form, "Bearer", ApiKey(), headers, ct);
        var body = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        var segments = Array(Property(body, "segments")).Select(item => new TranscriptionSegment { Text = String(item, "text") ?? "",
            StartSecond = Number(item, "start") ?? 0, EndSecond = Number(item, "end") ?? 0 }).Where(segment => segment.Text.Length > 0).ToArray();
        return new() { Text = String(body, "text") ?? string.Join(' ', segments.Select(segment => segment.Text)), Segments = segments,
            Language = String(body, "language"), DurationInSeconds = Number(body, "duration") ?? Number(body, "duration_seconds"),
            ProviderMetadata = NativeMediaOptions.Metadata(Id, body), Response = new() { ModelId = model, Body = body,
                Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(upstream) } };
    }

    public async IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var (mime, extension) = request.InputAudioFormat.Type.ToLowerInvariant() switch
        {
            "wav" or "audio/wav" => ("audio/wav", "wav"), "mp3" or "audio/mpeg" => ("audio/mpeg", "mp3"),
            "flac" or "audio/flac" => ("audio/flac", "flac"), "ogg" or "audio/ogg" => ("audio/ogg", "ogg"),
            "mp4" or "m4a" or "audio/mp4" => ("audio/mp4", "m4a"), "webm" or "audio/webm" => ("audio/webm", "webm"),
            _ => throw new ProviderRequestException("Unsupported transcription audio format.", 415)
        };
        const int maxBytes = 25 * 1024 * 1024;
        if (request.Audio.Length > ((maxBytes + 2) / 3) * 4) throw new ProviderRequestException("Audio is too large.", 413);
        byte[] bytes;
        try { bytes = Convert.FromBase64String(request.Audio); }
        catch (FormatException) { throw new ProviderRequestException("Invalid base64 audio."); }
        using var audio = new MemoryStream(bytes, writable: false);
        var result = await TranscribeAsync(request.Model, audio, mime, $"audio.{extension}", null,
            NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, TranscriptionControls), headers, ct);
        yield return new TranscriptionStreamStartPart();
        yield return new TranscriptionResponseMetadataPart { ModelId = request.Model, Timestamp = DateTime.UtcNow };
        if (request.IncludeRawChunks == true && result.Response?.Body is JsonElement raw) yield return new TranscriptionRawPart { RawValue = raw };
        if (result.Text is { Length: > 0 } text) yield return new TranscriptionDeltaPart { Delta = text };
        yield return new TranscriptionFinishPart { Text = result.Text, ProviderMetadata = result.ProviderMetadata };
    }

    private static double? Number(JsonElement body, string name) => Property(body, name) is { ValueKind: JsonValueKind.Number } value
        && value.TryGetDouble(out var number) ? number : null;
}
