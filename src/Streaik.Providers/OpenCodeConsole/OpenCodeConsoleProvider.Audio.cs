using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class OpenCodeConsoleProvider : INativeAudioSpeechProvider, IStreamingSpeechEventsProvider,
    IRawAudioTranscriptionProvider, ITranscriptionProvider, IStreamingTranscriptionProvider
{
    private const int TranscriptionLimit = 25 * 1024 * 1024;
    private const string SpeechPath = "openai/v1/audio/speech";
    private static readonly HashSet<string> SpeechOptions = new(StringComparer.OrdinalIgnoreCase) { "model", "input", "stream_format" };
    private readonly CompatibleTranscriptionEndpoints transcription = new(clients, credentials, Id,
        path: "openai/v1/audio/transcriptions", includeResponseMetadata: true, batchResponseFormat: null,
        sanitizeResponseMetadata: true, prepareFields: ValidateTranscriptionOptions, legacyMetadata: true,
        maxMultipartBytes: TranscriptionLimit, usageCost: OpenCodeCost, extendedAudioFormats: true,
        transcriptDuration: body => Property(Property(body, "usage"), "seconds") is { ValueKind: JsonValueKind.Number } seconds
            && seconds.TryGetDouble(out var duration) && double.IsFinite(duration) && duration >= 0 ? duration : null);

    private static void ValidateTranscriptionOptions(Dictionary<string, JsonElement> fields)
    {
        if (fields.TryGetValue("response_format", out var format) && format.ValueKind != JsonValueKind.Null
            && !(format.ValueEquals("json") || format.ValueEquals("verbose_json")))
            throw new ProviderRequestException("Only response_format json and verbose_json are supported.");
    }

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await RequireModelAsync(model, "transcription", ct);
        if (request.Files.Count != 1 || request.Files.GetFile("file") is not { Length: > 0 } file)
            throw new ProviderRequestException("Expected exactly one nonempty 'file' upload.");
        if (file.Length >= TranscriptionLimit) throw new ProviderRequestException("The multipart request exceeds 25 MiB.", 413);
        return await transcription.NativeAsync(model, request, headers, ct, bracketArrays: true);
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await RequireModelAsync(model, "transcription", ct);
        var buffer = await BoundedBytesAsync(audio, TranscriptionLimit, ct);
        using var content = new MemoryStream(buffer.Array!, buffer.Offset, buffer.Count, writable: false);
        return await transcription.TranscribeAsync(model, content, mediaType, fileName, language, options, headers, ct);
    }

    public async IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        await RequireModelAsync(request.Model, "transcription", ct);
        await foreach (var item in transcription.StreamAsync(request, headers, ct)) yield return item;
    }

    public Task<HttpResponseMessage> SpeakNativeAsync(string model, JsonElement request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = ToObject(request);
        payload["model"] = model;
        return SendSpeechAsync(model, payload, headers, ct);
    }

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SendSpeechAsync(request.Model, SpeechPayload(request, "audio"), headers, ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeechEventsAsync(request, false, headers, ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Text is not { Length: > 0 } || request.Text.Any(part => part is null || part.Text is null || part.ProviderOptions is not null))
            throw new ProviderRequestException("OpenCode speech requires text with one voice and one set of options per request.");
        var voices = request.Text.Select(part => part.Voice ?? request.Voice).Distinct().ToArray();
        if (voices.Length != 1) throw new ProviderRequestException("OpenCode speech uses one voice per request.");
        var options = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, SpeechOptions);
        if (request.Language is { } language) NativeMediaOptions.Set(options, "language", language);
        return SpeechEventsAsync(new()
        {
            Model = request.Model, Input = string.Concat(request.Text.Select(part => part.Text)), Voice = voices[0],
            ResponseFormat = request.OutputFormat?.Type, Speed = request.Speed, Instructions = request.Instructions,
            AdditionalProperties = options
        }, request.IncludeRawChunks == true, headers, ct);
    }

    private static Dictionary<string, JsonElement> SpeechPayload(AudioSpeechRequest request, string format)
    {
        var body = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true,
            scopedOverrides: new HashSet<string>(StringComparer.Ordinal) { "voice", "speed", "response_format", "instructions" });
        NativeMediaOptions.Set(body, "stream_format", format);
        return body;
    }

    private async Task<HttpResponseMessage> SendSpeechAsync(string model, object body, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await RequireModelAsync(model, "speech", ct);
        using var client = CreateClient();
        return await SendAsync(client, HttpMethod.Post, SpeechPath, JsonContent.Create(body, options: Json), "Bearer", ApiKey(), headers, ct);
    }

    private async IAsyncEnumerable<StreamingSpeechPart> SpeechEventsAsync(AudioSpeechRequest request, bool rawChunks,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var body = SpeechPayload(request, "sse");
        using var response = await SendSpeechAsync(request.Model, body, headers, ct);
        if (response.Content.Headers.ContentType?.MediaType != "text/event-stream") throw new IOException("OpenCode did not return a speech event stream.");
        var format = String(JsonSerializer.SerializeToElement(body, Json), "response_format");
        var mime = format switch { "wav" => "audio/wav", "aac" => "audio/aac", "opus" => "audio/opus", "flac" => "audio/flac", "pcm" => "audio/pcm", _ => "audio/mpeg" };
        yield return new SpeechStreamStartPart();
        yield return new SpeechResponseMetadataPart { ModelId = request.Model, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(response) };
        await foreach (var item in NativeHttp.ReadSseAsync<JsonElement>(response, Json, _ => false, ct))
        {
            if (rawChunks) yield return new SpeechRawPart { RawValue = item };
            switch (String(item, "type"))
            {
                case "speech.audio.delta" when String(item, "audio") is { Length: > 0 } data:
                    yield return new SpeechAudioPart { Audio = data, AudioFormat = new() { Type = mime } };
                    break;
                case "speech.audio.done":
                    yield return new SpeechFinishPart { ProviderMetadata = ReportedProviderCost.Attach(NativeMediaOptions.Metadata(Id, item), OpenCodeCost(item)) };
                    yield break;
                case "error":
                    throw new IOException("OpenCode reported a streaming speech error.");
            }
        }
        throw new IOException("OpenCode ended the speech stream before its final event.");
    }
}
