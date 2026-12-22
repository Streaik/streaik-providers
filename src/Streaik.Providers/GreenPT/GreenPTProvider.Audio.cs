using System.Net.Http.Headers;
using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.GreenPT;

internal sealed partial class GreenPTProvider : ITranscriptionProvider, IChatAudioRoutingProvider
{
    private static readonly HashSet<string> AudioFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "audio", "file", "response_format", "stream", "timestamp_granularities", "timestamp_granularities[]" };

    public bool IsSpeechModel(string model) => false;
    public bool IsTranscriptionModel(string model) => model is "green-s" or "green-s-pro";

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("GreenPT transcription supports green-s and green-s-pro.", 422);
        var query = NativeMediaOptions.Read(Id, options, AudioFields, legacyMetadata: true);
        if (query.TryGetValue("diarize", out var diarize) && diarize.ValueKind is not JsonValueKind.Null && query.TryGetValue("diarize_model", out var diarizeModel)
            && diarizeModel.ValueKind is not JsonValueKind.Null) throw new ProviderRequestException("GreenPT cannot use diarize and diarize_model together.");
        if (language is not null) NativeMediaOptions.Set(query, "language", language);
        NativeMediaOptions.Set(query, "model", model);
        var path = "listen?" + string.Join("&", query.Select(x => Uri.EscapeDataString(x.Key) + "=" + Uri.EscapeDataString(WireValue(x.Value))));
        if (!MediaTypeHeaderValue.TryParse(mediaType, out var type)) throw new ProviderRequestException("Invalid transcription media type.", 415);
        var key = ApiKey();
        using var client = CreateClient();
        using var content = new StreamContent(audio);
        content.Headers.ContentType = type;
        using var upstream = await SendAsync(client, HttpMethod.Post, path, content, "Token", key, headers, ct);
        var raw = NativeMediaOptions.SafeResult(await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct), key);
        var channel = Array(Property(Property(raw, "results"), "channels")).FirstOrDefault();
        var alternative = Array(Property(channel, "alternatives")).FirstOrDefault();
        var text = String(alternative, "transcript") ?? "";
        var duration = Number(Property(raw, "metadata"), "duration");
        var segments = new List<TranscriptionSegment>();
        var words = new List<string>();
        double start = 0, end = 0;
        double? speaker = null;
        foreach (var word in Array(Property(alternative, "words")))
        {
            if (String(word, "word") is not { Length: > 0 } value) continue;
            var next = Number(word, "speaker");
            if (words.Count != 0 && speaker != next) Flush();
            if (words.Count == 0) start = Number(word, "start") ?? end;
            speaker = next;
            end = Number(word, "end") ?? start;
            words.Add(value);
        }
        Flush();
        if (segments.Count == 0 && text.Length != 0) segments.Add(new() { Text = text, StartSecond = 0, EndSecond = duration ?? 0 });
        return new() { Text = text, Language = String(channel, "detected_language") ?? language, DurationInSeconds = duration, Segments = segments,
            ProviderMetadata = NativeMediaOptions.Metadata(Id, raw), Response = new() { ModelId = model, Body = raw, Timestamp = DateTime.UtcNow } };

        void Flush()
        {
            if (words.Count == 0) return;
            segments.Add(new() { Text = string.Join(' ', words), StartSecond = start, EndSecond = end });
            words.Clear();
        }
    }

    private static double? Number(JsonElement row, string name)
        => Property(row, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out var number) ? number : null;
}
