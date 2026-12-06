using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class EverypixelLabsProvider : ISpeechProvider, IStreamingSpeechEventsProvider,
    ITranscriptionProvider, IStreamingTranscriptionProvider, IChatAudioRoutingProvider
{
    private static readonly HashSet<string> SpeechFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "text", "input", "voice", "speaker", "stream", "stream_format", "response_format", "speed", "instructions" };
    private static readonly HashSet<string> TranscriptionFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "file", "audio_url", "stream", "response_format", "timestamp_granularities", "timestamp_granularities[]" };

    public bool IsSpeechModel(string model) => model.Equals("tts_create", StringComparison.OrdinalIgnoreCase);
    public bool IsTranscriptionModel(string model) => model.Equals("transcribe", StringComparison.OrdinalIgnoreCase);

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (audio, mime, metadata) = await SynthesizeAsync(request, headers, ct);
        var content = new ByteArrayContent(Convert.FromBase64String(audio));
        content.Headers.ContentType = new(mime);
        return new SpeechProviderResponse(content, metadata);
    }

    private async Task<(string Audio, string Mime, Dictionary<string, JsonElement> Metadata)> SynthesizeAsync(
        AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("EverypixelLabs supports the tts_create speech model.", 422);
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("EverypixelLabs speech requires text input.");
        var options = Read(Id, request.AdditionalProperties, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        var speaker = request.Voice ?? StringOption(options, "speaker") ?? StringOption(options, "voice");
        if (string.IsNullOrWhiteSpace(speaker)) throw new ProviderRequestException("EverypixelLabs speech requires a speaker.");
        foreach (var name in options.Keys.Where(SpeechFields.Contains).ToArray()) options.Remove(name);
        Set(options, "text", request.Input);
        Set(options, "speaker", speaker.Trim());
        if (!options.ContainsKey("prompt") && !string.IsNullOrWhiteSpace(request.Instructions)) Set(options, "prompt", request.Instructions);

        var (started, final) = await RunAsync("tts_create", options, headers, ct);
        var uri = OutputUrls(final).FirstOrDefault() ?? throw new JsonException("EverypixelLabs returned no audio output.");
        var fallback = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() switch
        {
            ".wav" => "audio/wav", ".flac" => "audio/flac", ".ogg" or ".opus" => "audio/ogg", ".m4a" or ".mp4" => "audio/mp4", _ => "audio/mpeg"
        };
        using var delivery = clients.CreateClient(Assets);
        var (audio, mime) = await PublicMediaDelivery.DownloadAsync(delivery, uri.AbsoluteUri, fallback, AudioLimit, ct);
        return (audio, mime, TaskMetadata(started.Id!, final, started));
    }

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct) => SpeechEvents(request, headers, ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var voice = request.Voice ?? request.Text.FirstOrDefault()?.Voice;
        if (request.Text.Any(part => part.Voice is not null && part.Voice != voice || part.ProviderOptions?.Count > 0))
            throw new ProviderRequestException("EverypixelLabs speech supports one voice and request-level options per task.", 422);
        var options = ReadScoped(Id, request.ProviderOptions, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        if (request.Language is not null) Set(options, "language", request.Language);
        return SpeechEvents(new() { Model = request.Model, Input = string.Concat(request.Text.Select(part => part.Text)),
            Voice = voice, Instructions = request.Instructions, Speed = request.Speed, ResponseFormat = request.OutputFormat?.Type,
            AdditionalProperties = options }, headers, ct);
    }

    private async IAsyncEnumerable<StreamingSpeechPart> SpeechEvents(AudioSpeechRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var (audio, mime, metadata) = await SynthesizeAsync(request, headers, ct);
        var warnings = new List<object>();
        if (request.Speed is not null) warnings.Add(new { type = "unsupported", feature = "speed" });
        if (request.ResponseFormat is not null) warnings.Add(new { type = "ignored", feature = "outputFormat" });
        yield return new SpeechStreamStartPart { Warnings = warnings };
        yield return new SpeechAudioPart { Audio = audio, AudioFormat = new() { Type = mime } };
        yield return new SpeechFinishPart { ProviderMetadata = metadata };
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => await TranscribeAsync(model, await BoundedBase64Async(audio, AudioLimit, ct), mediaType, language, options, headers, ct);

    private async Task<TranscriptionResponse> TranscribeAsync(string model, string audio, string mediaType,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("EverypixelLabs supports the transcribe model.", 422);
        if (audio.Length > AudioLimit * 4L / 3 + 256) throw new ProviderRequestException("EverypixelLabs audio input is too large.", 413);
        var fields = Read(Id, options, TranscriptionFields);
        Set(fields, "audio_url", MediaInput(audio, mediaType));
        if (!string.IsNullOrWhiteSpace(language)) Set(fields, "language", language);
        var (started, final) = await RunAsync("transcribe", fields, headers, ct);
        var result = Property(final.Body, "result");
        var text = result.ValueKind == JsonValueKind.String ? result.GetString() : Text(result);
        return new() { Text = text ?? Text(final.Body) ?? throw new JsonException("EverypixelLabs returned no transcription text."),
            Language = String(result, "language") ?? String(final.Body, "language"),
            DurationInSeconds = Number(result, "duration") ?? Number(final.Body, "duration"),
            Segments = Array(Property(result, "segments")).Select(segment => new TranscriptionSegment { Text = String(segment, "text") ?? "",
                StartSecond = Number(segment, "start") ?? 0, EndSecond = Number(segment, "end") ?? 0 }).ToArray(),
            ProviderMetadata = TaskMetadata(started.Id!, final, started),
            Response = new() { Timestamp = DateTime.UtcNow, ModelId = model, Body = Safe(final.Body) } };

        static string? Text(JsonElement body) => String(body, "text") ?? String(body, "transcript") ?? String(body, "transcription");
        static double? Number(JsonElement body, string name) => Property(body, name) is { ValueKind: JsonValueKind.Number } value ? value.GetDouble() : null;
    }

    public async IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        yield return new TranscriptionStreamStartPart();
        var result = await TranscribeAsync(request.Model, request.Audio, request.InputAudioFormat.Type, null,
            ReadScoped(Id, request.ProviderOptions, TranscriptionFields), headers, ct);
        if (result.Text.Length > 0) yield return new TranscriptionDeltaPart { Delta = result.Text };
        yield return new TranscriptionFinishPart { Text = result.Text, Segments = result.Segments ?? [], Language = result.Language,
            DurationInSeconds = result.DurationInSeconds, ProviderMetadata = result.ProviderMetadata };
    }

    private static string? StringOption(IReadOnlyDictionary<string, JsonElement> options, string name)
        => options.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
