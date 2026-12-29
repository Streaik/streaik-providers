using System.Globalization;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.FOTOhub;

internal sealed partial class FOTOhubProvider : INativeAudioSpeechProvider, ITranscriptionProvider
{
    public Task<HttpResponseMessage> SpeakNativeAsync(string model, JsonElement request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var speech = request.Deserialize<AudioSpeechRequest>(Json) ?? throw new ProviderRequestException("Missing speech request.");
        speech.Model = model;
        return SpeakAsync(speech, headers, ct);
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = Read(Id, request.AdditionalProperties, Controls, legacyMetadata: true);
        Set(body, "text", request.Input);
        var model = request.Model;
        var voice = request.Voice ?? StringOption(body, "voice") ?? StringOption(body, "voice_id");
        if (model.StartsWith("grok/", StringComparison.Ordinal))
        {
            voice = model[5..];
            model = "grok";
        }
        body.Remove("voice");
        body.Remove("voice_id");
        if (voice is not null) Set(body, model == "speech/gpt" ? "voice" : "voice_id", voice);
        if (model is "tts/polly" or "tts/azure")
        {
            if (request.ResponseFormat is { } format) body.TryAdd("output_format", JsonSerializer.SerializeToElement(format));
            using var client = CreateClient();
            using var message = NativeHttp.Post($"ai/{model}/synthesize", body, ChatAuth(), WithIdempotency(headers), Json, "audio/*");
            using var upstream = await NativeHttp.SendAsync(client, message, ct);
            string? Header(string name) => upstream.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;
            decimal? cost = decimal.TryParse(Header("X-Cost-USD"), NumberStyles.Float, CultureInfo.InvariantCulture, out var price) && price >= 0 ? price : null;
            int? chars = int.TryParse(Header("X-Characters"), out var count) && count >= 0 ? count : null;
            var info = JsonSerializer.SerializeToElement(new { model, characters_processed = chars }, Json);
            var audio = upstream.Content;
            upstream.Content = null;
            return new SpeechProviderResponse(audio, Details(info, cost)) { Usage = UsageCounts(info, "characters_processed") };
        }
        if (model == "speech/gpt")
        {
            if (request.Instructions is not null) Set(body, "instructions", request.Instructions);
        }
        else
        {
            Set(body, "model", model);
            if (request.Speed.HasValue) Set(body, "speed", request.Speed);
        }
        var raw = await SubmitAsync(model == "speech/gpt" ? "ai/generate/speech/gpt" : "ai/generate/speech", body, headers, ct);
        using var assets = CreateClient(Assets);
        var (data, mime) = await PublicMediaDelivery.DownloadBytesAsync(assets, AudioUrl(raw),
            String(raw, "format") == "wav" ? "audio/wav" : "audio/mpeg", 32 * 1024 * 1024, ct);
        var content = new ByteArrayContent(data.Array!, data.Offset, data.Count);
        content.Headers.ContentType = new(mime);
        return new SpeechProviderResponse(content, Details(raw, Charge(raw)))
            { Usage = NativeUsage(raw) ?? UsageCounts(raw, "characters_processed") };
    }

    private static string AudioUrl(JsonElement raw) => String(raw, "audio_url") ?? throw new JsonException("Missing FOTOhub audio URL.");

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("FOTOhub requires a public HTTPS audio_url, not an uploaded file.", 422);

    internal async Task<TranscriptionResponse> TranscribeUrlAsync(string model, string? url, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = Read(Id, options, Controls, legacyMetadata: true);
        if (url is not null && body.ContainsKey("audio_url")) throw new ProviderRequestException("Send a single audio source.");
        Set(body, "model", model);
        Set(body, "audio_url", Source(url ?? StringOption(body, "audio_url")));
        if (language is not null) Set(body, "language", language);
        var raw = await SubmitAsync("ai/transcribe", body, headers, ct);
        var words = Array(Property(raw, "words")).Select(word => new TranscriptionSegment
        {
            Text = String(word, "text") ?? throw new JsonException("Missing transcription word."),
            StartSecond = word.GetProperty("start").GetDouble(), EndSecond = word.GetProperty("end").GetDouble()
        }).ToArray();
        return new()
        {
            Text = String(raw, "text") ?? throw new JsonException("Missing FOTOhub transcript."), Language = String(raw, "language"),
            DurationInSeconds = (double?)Amount(Property(raw, "duration")), Words = words.Length > 0 ? words : null,
            Usage = NativeUsage(raw) ?? UsageCounts(raw, "minutes_billed", "duration"), ProviderMetadata = Details(raw, Charge(raw)),
            Response = new() { ModelId = model, Timestamp = DateTime.UtcNow }
        };
    }

    internal async Task<(Dictionary<string, JsonElement> Metadata, object Content)> GenerateAudioAsync(string model, string prompt,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = ReadScoped(Id, options, Controls);
        if (model != "sfx") Set(body, "model", model);
        Set(body, "prompt", prompt);
        var (raw, charge) = await GenerateAsync(IsEffect(model) ? "sfx" : "music", body, headers, ct);
        using var assets = CreateClient(Assets);
        var (data, mimeType) = await PublicMediaDelivery.DownloadAsync(assets, AudioUrl(raw), "audio/mpeg", 32 * 1024 * 1024, ct);
        return (Details(raw, charge ?? Estimate(model, raw)), new { type = "audio", mimeType, data });
    }
}
