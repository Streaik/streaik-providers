using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class WaveTranscribeRegistration
{
    public static IServiceCollection AddWaveTranscribe(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, WaveTranscribeProvider.Id, "https://api.transcribe.wave.co/v1/");
        return services.AddProvider<WaveTranscribeProvider>(WaveTranscribeProvider.Id);
    }
}

internal sealed class WaveTranscribeProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, ITranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "wavetranscribe";
    private const int FileLimit = 25 * 1024 * 1024;

    public bool IsSpeechModel(string model) => false;
    public bool IsTranscriptionModel(string model) => model == "wave-transcribe-1";

    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct)
        => StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct);

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Unknown Wave Transcribe model.", 404);
        var key = RequiredKey(credentials, Id);
        var fields = MediaJobs.FileOptions(Id, audio, options, "diarize", "include_words", "speaker_similarity", "webhook_url", "stream");
        if (fields.ContainsKey("webhook_url") || fields.Remove("stream", out var stream) && stream.ValueKind == JsonValueKind.True)
            throw new ProviderRequestException("Wave Transcribe accepts synchronous files only.", 422);
        fields["language"] = JsonSerializer.SerializeToElement(language ?? NativeMediaOptions.StringOption(fields, "language") ?? "auto");
        fields.TryAdd("diarize", JsonSerializer.SerializeToElement(true));
        fields.TryAdd("include_words", JsonSerializer.SerializeToElement(true));
        fields["zero_retention"] = JsonSerializer.SerializeToElement(true);
        fields["response_format"] = JsonSerializer.SerializeToElement("json");
        if (audio.CanSeek && audio.Length - audio.Position > FileLimit) throw new ProviderRequestException("Wave Transcribe accepts files up to 25 MB.", 413);
        var bytes = await BoundedBytesAsync(audio, FileLimit, ct);
        using var form = new MultipartFormDataContent();
        AddFile(form, "file", new MemoryStream(bytes.Array!, bytes.Offset, bytes.Count, false), mediaType, fileName);
        AddFields(form, ToObject(fields));
        using var client = clients.CreateClient(Id);
        using var response = await SendAsync(client, HttpMethod.Post, "transcribe", form, "Bearer", key, headers, ct, raw => String(raw, "code"));
        var raw = NativeMediaOptions.SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key);
        var usage = UsageCounts(raw, "audio_duration_seconds", "billed_duration_seconds", "cost_usd", "cost_micro_usd");
        // These are two units of the same charge, not additive fees.
        var cost = ReportedProviderCost.Amount(Property(raw, "cost_usd")) ?? ReportedProviderCost.Amount(Property(raw, "cost_micro_usd")) / 1_000_000m;
        var segments = Array(Property(raw, "utterances")).Select(x => Timing(x, "text")).ToArray();
        var words = Array(Property(raw, "words")).Select(x => Timing(x, "word")).ToArray();
        var duration = HttpFileTranscription.Number(raw, "audio_duration_seconds");
        var text = String(raw, "text") ?? throw new JsonException("Missing Wave transcript.");
        var body = JsonSerializer.SerializeToElement(new { text, duration, usage, language = String(raw, "language"),
            segments = segments.Select((s, id) => new { id, s.speaker, s.text, s.start, s.end }),
            words = words.Select(w => new { w.speaker, word = w.text, w.start, w.end }) }, Json);
        return new() { Text = text, DurationInSeconds = duration, Language = String(raw, "language"), Usage = usage,
            Segments = segments.Select(Segment).ToArray(), Words = words.Select(Segment).ToArray(),
            ProviderMetadata = ReportedProviderCost.Attach(NativeMediaOptions.Metadata(Id, raw), cost),
            Response = new() { Timestamp = DateTime.UtcNow, ModelId = model, Body = body } };
    }

    private static (string? speaker, string text, double start, double end) Timing(JsonElement item, string field)
    {
        if (HttpFileTranscription.Number(item, "start") is not double start || HttpFileTranscription.Number(item, "end") is not double end
            || start < 0 || end < start || String(item, field) is not { } text) throw new JsonException("Invalid Wave timestamp or text.");
        return (String(item, "speaker"), text, start / 1000, end / 1000);
    }

    private static TranscriptionSegment Segment((string? speaker, string text, double start, double end) item)
        => new() { Text = item.text, StartSecond = item.start, EndSecond = item.end };
}
