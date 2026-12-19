using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.RewindAI;

internal sealed partial class RewindAIProvider
{
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "text", "stream", "stream_format", "response_format" };
    private static readonly HashSet<string> TranscriptionControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "audio", "file", "stream", "response_format" };

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("Speech input is required.");
        var key = ApiKey();
        var body = Options(request.AdditionalProperties, SpeechControls);
        NativeMediaOptions.Set(body, "text", request.Input);
        if (!body.ContainsKey("voice")) SetIfPresent(body, "voice", request.Voice);
        if (!body.ContainsKey("speed")) SetIfPresent(body, "speed", request.Speed);
        if (!body.ContainsKey("format") && request.ResponseFormat is not null)
            NativeMediaOptions.Set(body, "format", SpeechWire.Format(request.ResponseFormat));
        var format = body.GetValueOrDefault("format") is { ValueKind: JsonValueKind.String } native ? native.GetString() : request.ResponseFormat;
        return SpeechWire.SendAsync(CreateClient(), Id, body, Bearer(key), headers, SpeechWire.Format(format), sse: false, ct, "tts/");
    }

    // The upstream sends binary audio; the gateway supplies the existing speech event framing.
    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = ApiKey();
        var fields = Options(options, TranscriptionControls);
        if (!string.IsNullOrWhiteSpace(language)) fields.TryAdd("language", JsonSerializer.SerializeToElement(language));
        using var form = new MultipartFormDataContent();
        AddFile(form, "file", audio, mediaType, fileName);
        foreach (var (name, value) in fields)
            if (value.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);
        using var client = CreateClient();
        using var upstream = await SendAsync(client, HttpMethod.Post, "stt/", form, "Bearer", key, headers, ct);
        var raw = NativeMediaOptions.SafeResult(await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct), key);
        var data = Property(raw, "data");
        var text = String(raw, "text") ?? String(raw, "transcript") ?? String(raw, "transcription")
            ?? String(data, "text") ?? String(data, "transcript") ?? String(data, "transcription")
            ?? throw new JsonException("RewindAI returned no transcript.");
        return new() { Text = text, Language = String(raw, "language") ?? String(data, "language"),
            ProviderMetadata = NativeMediaOptions.Metadata(Id, raw), Response = new() { ModelId = model, Body = raw,
                Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(upstream) } };
    }

    public async IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var type = request.InputAudioFormat?.Type?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(type)) throw new ProviderRequestException("An input audio format is required.");
        var mime = type.StartsWith("audio/", StringComparison.Ordinal) ? type : type == "mp3" ? "audio/mpeg" : "audio/" + type;
        var attachment = request.Audio.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            ? EmbeddedAttachment.FromDataUrl(request.Audio, null) : EmbeddedAttachment.FromBase64(request.Audio, mime, null);
        if (!attachment.MediaType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
            throw new ProviderRequestException("An audio MIME type is required.");
        using var audio = new MemoryStream(attachment.Bytes, writable: false);
        var result = await TranscribeAsync(request.Model, audio, attachment.MediaType,
            attachment.MediaType == "audio/mpeg" ? "audio.mp3" : "audio." + attachment.MediaType[6..], null, request.ProviderOptions, headers, ct);
        var response = result.Response!;
        yield return new TranscriptionStreamStartPart { Warnings = result.Warnings };
        yield return new TranscriptionResponseMetadataPart { Timestamp = response.Timestamp, ModelId = response.ModelId,
            Body = response.Body, Headers = response.Headers };
        if (request.IncludeRawChunks == true) yield return new TranscriptionRawPart { RawValue = response.Body };
        if (result.Text.Length > 0) yield return new TranscriptionDeltaPart { Delta = result.Text };
        yield return new TranscriptionFinalPart { Text = result.Text, ProviderMetadata = result.ProviderMetadata };
        yield return new TranscriptionFinishPart { Text = result.Text, Language = result.Language, ProviderMetadata = result.ProviderMetadata };
    }
}
