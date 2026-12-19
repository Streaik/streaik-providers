using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Speko;

internal sealed partial class SpekoProvider : INativeAudioSpeechProvider, IStreamingSpeechProvider, IChatAudioRoutingProvider,
    ITranscriptionProvider, IStreamingTranscriptionProvider
{
    private static readonly string[] TtsFields = ["intent", "voice", "speed", "workload", "providerOptions", "delivery", "constraints", "sampleRate", "instructions"];
    private static readonly HashSet<string> SpeechReserved = new(StringComparer.OrdinalIgnoreCase) { "model", "text", "input", "stream", "stream_format", "response_format" };
    private static readonly string[] SttFields = ["keywords", "language", "workload", "diarization", "speakersExpected", "smartFormat", "fillerWords",
        "profanityFilter", "wordTimestamps"];
    private static readonly HashSet<string> TranscriptionReserved = new(StringComparer.OrdinalIgnoreCase) { "model", "audio", "file" };

    public bool IsSpeechModel(string model) => model == Speech || model.Split(':', 2) is [{ Length: > 0 }, { Length: > 0 }];
    public bool IsTranscriptionModel(string model) => model == Transcription;

    public Task<HttpResponseMessage> SpeakNativeAsync(string model, JsonElement request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var parsed = request.Deserialize<AudioSpeechRequest>(Json) ?? throw new ProviderRequestException("Missing speech request.");
        parsed.Model = model;
        return SynthesizeAsync(parsed, headers, native: true, ct);
    }

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SynthesizeAsync(request, headers, native: false, ct);

    private async Task<HttpResponseMessage> SynthesizeAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, bool native, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("Unknown Speko speech model.", 404);
        var raw = NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechReserved, legacyMetadata: true);
        var body = raw.Where(pair => TtsFields.Contains(pair.Key, StringComparer.Ordinal)).ToDictionary();
        var extra = request.AdditionalProperties;
        var providerOptions = extra?.GetValueOrDefault("providerOptions") ?? default;
        var scoped = extra?.GetValueOrDefault(Id) ?? default;
        if (scoped.ValueKind != JsonValueKind.Object) scoped = Property(providerOptions, Id);
        if (Property(scoped, "providerOptions") is { ValueKind: JsonValueKind.Object } ttsOptions) body["providerOptions"] = ttsOptions;
        else if (providerOptions.ValueKind == JsonValueKind.Object && Property(providerOptions, Id).ValueKind == JsonValueKind.Undefined)
            body["providerOptions"] = providerOptions;
        var language = raw.GetValueOrDefault("language");
        body["intent"] = RequireIntent(body.GetValueOrDefault("intent"), language.ValueKind == JsonValueKind.String ? language.GetString() : null);
        NativeMediaOptions.Set(body, "text", request.Input);
        var selection = request.Model.Split('/', 2);
        if (request.Model != Speech) NativeMediaOptions.Set(body, "model", selection[0]);
        if (request.Voice is { Length: > 0 } voice) NativeMediaOptions.Set(body, "voice", voice);
        if (request.Speed is { } speed) NativeMediaOptions.Set(body, "speed", speed);
        if (selection is [_, { Length: > 0 } selectedVoice]) NativeMediaOptions.Set(body, "voice", Uri.UnescapeDataString(selectedVoice));
        using var client = clients.CreateClient(Id);
        using var message = NativeHttp.Post("synthesize", body, Auth(), headers, Json, "*/*");
        using var upstream = await NativeHttp.SendAsync(client, message, ct, ErrorText);
        var receipts = NativeHttp.SafeResponseMetadataHeaders(upstream);
        foreach (var header in upstream.Headers.Where(header => header.Key.StartsWith("X-Speko-", StringComparison.OrdinalIgnoreCase)))
            receipts[header.Key.ToLowerInvariant()] = string.Join(", ", header.Value);
        HttpContent audio;
        JsonElement? link = null;
        if (upstream.Content.Headers.ContentType?.MediaType == "application/json")
        {
            link = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
            var url = String(link.Value, "url") ?? throw new JsonException("Missing Speko audio link.");
            PublicMediaDelivery.RequirePublicHttpsUri(url);
            if (native) audio = System.Net.Http.Json.JsonContent.Create(link.Value);
            else
            {
                using var delivery = clients.CreateClient(Assets);
                var (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, url, String(link.Value, "contentType") ?? "audio/mpeg", 32 * 1024 * 1024, ct);
                audio = new ByteArrayContent(Convert.FromBase64String(data));
                audio.Headers.ContentType = MediaTypeHeaderValue.Parse(mime);
            }
        }
        else
        {
            audio = upstream.Content;
            if (audio.Headers.ContentType?.MediaType is null or "application/octet-stream"
                && receipts.GetValueOrDefault("x-speko-audio-format") is { } actual && MediaTypeHeaderValue.TryParse(actual, out var type))
                audio.Headers.ContentType = type;
            upstream.Content = null;
        }
        return new SpeechProviderResponse(audio, NativeMediaOptions.Metadata(Id, new { headers = receipts, link })) { ResponseHeaders = receipts };
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var routing = new List<JsonElement>();
        await foreach (var (eventName, frame) in TranscribeEventsAsync(model, audio, mediaType, language, options, headers, ct))
        {
            if (eventName == "meta") routing.Add(frame);
            else if (eventName == "done") return new TranscriptionResponse
            {
                Text = String(frame, "text") ?? throw new JsonException("Missing Speko transcript."),
                Segments = Segments(frame), ProviderMetadata = NativeMediaOptions.Metadata(Id, new { result = frame, routing }),
                Response = new() { ModelId = model, Body = frame, Timestamp = DateTime.UtcNow }
            };
        }
        throw new IOException("Speko transcription did not finish.");
    }

    public async IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        using var audio = new MemoryStream(Convert.FromBase64String(request.Audio), writable: false);
        var type = request.InputAudioFormat.Type switch { "wav" => "audio/wav", "mp3" => "audio/mpeg", "pcm" => "audio/pcm", var mime => mime };
        if (type == "audio/pcm" && request.InputAudioFormat.Rate is > 0 and var rate)
            type += ";rate=" + rate.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var started = false;
        var routing = new List<JsonElement>();
        var segment = 0;
        await foreach (var (eventName, frame) in TranscribeEventsAsync(request.Model, audio, type, null, request.ProviderOptions, headers, ct))
        {
            if (!started) { yield return new TranscriptionStreamStartPart(); started = true; }
            if (request.IncludeRawChunks == true) yield return new TranscriptionRawPart { RawValue = frame };
            switch (eventName)
            {
                case "meta":
                    routing.Add(frame);
                    yield return new TranscriptionResponseMetadataPart { ModelId = String(frame, "model"), Timestamp = DateTime.UtcNow, Body = frame };
                    break;
                case "transcript" when String(frame, "text") is { } text:
                    var metadata = NativeMediaOptions.Metadata(Id, frame);
                    var id = $"transcript-{segment}";
                    if (Property(frame, "isFinal").ValueKind == JsonValueKind.True)
                    {
                        yield return new TranscriptionFinalPart { Id = id, Text = text, ProviderMetadata = metadata };
                        segment++;
                    }
                    else yield return new TranscriptionPartialPart { Id = id, Text = text, ProviderMetadata = metadata };
                    break;
                case "done":
                    yield return new TranscriptionFinishPart
                    {
                        Text = String(frame, "text") ?? throw new JsonException("Missing Speko transcript."), Segments = Segments(frame),
                        ProviderMetadata = NativeMediaOptions.Metadata(Id, new { result = frame, routing }),
                        Usage = Property(frame, "usage") is { ValueKind: JsonValueKind.Object } usage ? usage.Deserialize<Dictionary<string, JsonElement>>(Json) : null
                    };
                    break;
            }
        }
    }

    private async IAsyncEnumerable<(string Event, JsonElement Frame)> TranscribeEventsAsync(string model, Stream audio, string mediaType, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Unknown Speko transcription model.", 404);
        var native = NativeMediaOptions.Read(Id, options, TranscriptionReserved, legacyMetadata: true);
        var stt = native.TryGetValue("sttOptions", out var configured) ? configured.Deserialize<Dictionary<string, JsonElement>>(Json)
            ?? throw new ProviderRequestException("Speko sttOptions must be an object.") : new Dictionary<string, JsonElement>();
        foreach (var name in SttFields)
            if (native.TryGetValue(name, out var value)) stt[name] = value;
        if (!stt.ContainsKey("providerOptions"))
        {
            var providerOptions = options?.GetValueOrDefault("providerOptions") ?? default;
            var scoped = options?.GetValueOrDefault(Id) ?? default;
            if (scoped.ValueKind != JsonValueKind.Object) scoped = Property(providerOptions, Id);
            if (Property(scoped, "providerOptions") is { ValueKind: JsonValueKind.Object } sttOptions) stt["providerOptions"] = sttOptions;
            else if (providerOptions.ValueKind == JsonValueKind.Object && Property(providerOptions, Id).ValueKind == JsonValueKind.Undefined)
                stt["providerOptions"] = providerOptions;
        }
        var intent = RequireIntent(native.GetValueOrDefault("intent"), language);
        using var client = clients.CreateClient(Id);
        using var message = new HttpRequestMessage(HttpMethod.Post, "transcribe") { Content = new StreamContent(audio) };
        message.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(mediaType);
        message.Headers.Accept.ParseAdd("text/event-stream");
        message.Headers.Add("x-speko-intent", intent.GetRawText());
        if (native.TryGetValue("constraints", out var constraints)) message.Headers.Add("x-speko-constraints", constraints.GetRawText());
        if (stt.Count != 0) message.Headers.Add("x-speko-stt-options", JsonSerializer.Serialize(stt, Json));
        Auth()(message.Headers);
        NativeHttp.ApplyHeaders(message, headers);
        using var response = await NativeHttp.SendAsync(client, message, ct, ErrorText);
        await foreach (var part in EventsAsync(response, ct)) yield return part;
    }

    private static IEnumerable<TranscriptionSegment> Segments(JsonElement frame)
    {
        foreach (var word in Array(Property(frame, "words")))
            if (String(word, "text") is { } text && Property(word, "start") is { ValueKind: JsonValueKind.Number } start
                && Property(word, "end") is { ValueKind: JsonValueKind.Number } end)
                yield return new TranscriptionSegment { Text = text, StartSecond = start.GetDouble(), EndSecond = end.GetDouble() };
    }
}
