using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class CicoraProvider
{
    private static void TranscriptFields(Dictionary<string, JsonElement> fields)
    {
        fields.Remove("stream");
        if (fields.Remove("timestamp_granularities", out var times)) fields.TryAdd("timestamp_granularities[]", times);
        if (fields.ContainsKey("timestamp_granularities[]") || fields.GetValueOrDefault("diarize").ToString().Equals("true", StringComparison.OrdinalIgnoreCase))
            fields.TryAdd("response_format", JsonSerializer.SerializeToElement("verbose_json"));
    }
    protected override bool AdaptBatchTranscriptToStream => true;

    internal async Task<TranscriptionResponse> TranscribeJsonAsync(string model, IReadOnlyDictionary<string, JsonElement> fields,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = Read(Id, fields, new HashSet<string> { "model", "file", "stream" }, legacyMetadata: true);
        Set(body, "model", model);
        var source = body.GetValueOrDefault("input_audio");
        if ((String(source, "data") != null) == (String(source, "url") != null)) throw new ProviderRequestException("Provide one Cicora audio source.");
        using var client = CreateClient();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "audio/transcriptions", body, Bearer(ApiKey()), headers, Json, ct);
        raw = SafeResult(raw, ApiKey());
        return new() { Text = String(raw, "text") ?? throw new JsonException("Missing Cicora transcript."), Language = String(raw, "language"),
            DurationInSeconds = Property(raw, "duration") is { ValueKind: JsonValueKind.Number } duration ? duration.GetDouble() : null,
            Segments = Array(Property(raw, "segments")).Select(s => s.Deserialize<TranscriptionSegment>(Json)!).ToArray(),
            ProviderMetadata = Metadata(Id, raw), Usage = TranscriptionJson.Usage(raw),
            Response = new() { ModelId = model, Body = raw, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaderValues(upstream) } };
    }

    public override async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Model.Contains('/') && (await Catalog(ct)).FirstOrDefault(e => e.Model.Id == request.Model && e.Model.Type == "speech")
            is { Voice: { } voice, Parent: { } parent })
        {
            request.Model = parent;
            request.Voice = voice;
        }
        using var audio = await base.SpeakAsync(request, headers, ct);
        var details = NativeHttp.SafeResponseMetadataHeaders(audio);
        foreach (var name in new[] { "X-Audio-Sample-Rate", "X-Audio-Channels" })
            if (audio.Headers.TryGetValues(name, out var values)) details[name] = values.Single();
        int? Geometry(string name) => details.TryGetValue(name, out var value) && int.TryParse(value, out var n) && n > 0 ? n : null;
        var audioFormat = audio.Content.Headers.ContentType?.MediaType == "audio/mpeg" ? "mp3" : request.ResponseFormat ?? "pcm";
        return SpeechProviderResponse.TakeAudio(audio, request, Metadata(Id, new { headers = details, audioFormat,
            sampleRate = Geometry("X-Audio-Sample-Rate"), channels = Geometry("X-Audio-Channels") }));
    }
    protected override void PrepareSpeech(AudioSpeechRequest request, Dictionary<string, JsonElement> body)
    {
        body.Remove("stream");
        body.Remove("language");
        if (request.Voice != null) Set(body, "voice", request.Voice);
        if (request.AdditionalProperties?.TryGetValue("input", out var turns) == true && turns.ValueKind == JsonValueKind.Array) body["input"] = turns;
    }
    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);
}
