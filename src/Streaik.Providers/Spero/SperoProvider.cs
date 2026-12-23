using System.Globalization;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class SperoRegistration
{
    public static IServiceCollection AddSpero(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SperoProvider.Id, "https://api.spero.audio/v1/");
        return services.AddProvider<SperoProvider>(SperoProvider.Id);
    }
}

internal sealed class SperoProvider(IHttpClientFactory clients, IProviderCredentials credentials) : IModelListingProvider,
    INativeAudioSpeechProvider, IStreamingSpeechProvider, INativeAudioTranscriptionProvider,
    ITranscriptionProvider, IStreamingTranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "spero";
    private const string Speech = "spero-v1";
    private const int MaxFile = 25 * 1024 * 1024;
    private static readonly string[] MediaHeaders = ["X-Model", "X-Voice", "X-Characters", "X-Audio-Seconds", "X-Cost-USD",
        "X-Queue-Wait-Ms", "X-Request-Id", "X-Disclosure", "X-Data-Retention", "Cache-Control"];
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase) { "model", "input", "stream_format" };

    private CompatibleTranscriptionEndpoints Transcriptions => new(clients, credentials, Id, path: "audio/transcriptions",
        includeResponseMetadata: true, sanitizeResponseMetadata: true, acceptPlainText: true,
        bracketBatchArrays: false, billedCost: Cost, responseHeaders: Headers, audioSeconds: AudioSeconds);

    public bool IsSpeechModel(string model) => model == Speech;
    public bool IsTranscriptionModel(string model) => model is "odesa-1-pro" or "odesa-1-fast" or "odesa-1-mini";

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { Length: > 0 }) yield break;
        using var client = clients.CreateClient(Id);
        var catalog = await NativeHttp.GetAsync<JsonElement>(client, "models", _ => { }, ct);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in Array(Property(catalog, "data")))
            if (String(row, "id") is { } id && (IsSpeechModel(id) || IsTranscriptionModel(id)) && ids.Add(id)) yield return Model(id);

        // The public model catalog can return only TTS. The documented STT health route lists canonical STT IDs.
        if (!ids.Any(IsTranscriptionModel))
        {
            var health = await NativeHttp.GetAsync<JsonElement>(client, "stt/health", _ => { }, ct);
            foreach (var row in Array(Property(health, "models")))
                if (row.ValueKind == JsonValueKind.String && row.GetString() is { } id && IsTranscriptionModel(id) && ids.Add(id)) yield return Model(id);
        }

        Model Model(string id) => new() { Id = id, Name = id, OwnedBy = "Spero", Type = IsSpeechModel(id) ? "speech" : "transcription" };
    }

    public Task<HttpResponseMessage> SpeakNativeAsync(string model, JsonElement request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = NativeMediaOptions.Read(Id, request.EnumerateObject().ToDictionary(x => x.Name, x => x.Value), SpeechControls);
        fields["input"] = Property(request, "input");
        return SendSpeech(model, fields, headers, ct);
    }

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => Speak(request, headers, ct, stream: false);

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => Speak(request, headers, ct, stream: true);

    private Task<HttpResponseMessage> Speak(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct, bool stream)
    {
        var fields = NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechControls);
        NativeMediaOptions.Set(fields, "input", request.Input);
        if (request.Voice is { } voice) NativeMediaOptions.Set(fields, "voice", voice);
        if (request.ResponseFormat is { } format) NativeMediaOptions.Set(fields, "response_format", format.ToLowerInvariant() switch
        {
            "audio/pcm" or "pcm16" or "audio/l16" => "pcm", "audio/wav" or "audio/x-wav" => "wav", "audio/mpeg" => "mp3",
            "audio/basic" or "mulaw" => "ulaw", "audio/flac" => "flac", "audio/ogg" or "audio/opus" => "opus", _ => format
        });
        if (request.Speed is { } speed) NativeMediaOptions.Set(fields, "speed", speed);
        if (stream) NativeMediaOptions.Set(fields, "stream", true);
        return SendSpeech(request.Model, fields, headers, ct);
    }

    private async Task<HttpResponseMessage> SendSpeech(string model, Dictionary<string, JsonElement> fields,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(model)) throw new ProviderRequestException("Select a Spero speech model.", 422);
        NativeMediaOptions.Set(fields, "model", model);
        var streaming = fields.GetValueOrDefault("stream").ValueKind == JsonValueKind.True;
        var format = fields.GetValueOrDefault("response_format") is { ValueKind: JsonValueKind.String } f ? f.GetString()! : streaming ? "pcm" : "mp3";
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var upstream = await SendAsync(client, HttpMethod.Post, "audio/speech", JsonContent.Create(fields, options: Json), "Bearer", key, headers, ct);
        var info = Headers(upstream);
        var rate = fields.GetValueOrDefault("sample_rate") is { ValueKind: JsonValueKind.Number } sr && sr.TryGetInt32(out var hz)
            ? hz : format == "ulaw" ? 8000 : 24000;
        var response = new SpeechProviderResponse(upstream.Content, ReportedProviderCost.Attach(NativeMediaOptions.Metadata(Id,
            new { headers = info, audioFormat = format, sampleRate = rate }), Cost(upstream))) { StatusCode = upstream.StatusCode, ResponseHeaders = info };
        upstream.Content = null;
        return response;
    }

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        RequireTranscriptionModel(model);
        if (request.Files.GetFile("file")?.Length > MaxFile) throw new ProviderRequestException("Spero audio exceeds 25 MiB.", 413);
        if (request.TryGetValue("stream", out var stream) && stream.ToString() is not ("true" or "false"))
            throw new ProviderRequestException("Spero stream must be true or false.");
        return Transcriptions.NativeAsync(model, request, headers, ct);
    }

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        RequireTranscriptionModel(model);
        if (audio.CanSeek && audio.Length - audio.Position > MaxFile) throw new ProviderRequestException("Spero audio exceeds 25 MiB.", 413);
        return Transcriptions.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);
    }

    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        RequireTranscriptionModel(request.Model);
        return Transcriptions.StreamAsync(request, headers, ct);
    }

    private void RequireTranscriptionModel(string model)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Select a Spero Odesa transcription model.", 422);
    }

    internal Dictionary<string, string> Headers(HttpResponseMessage response) => HttpSpeechAudio.Headers(response, RequiredKey(credentials, Id), MediaHeaders);

    internal static decimal? Cost(HttpResponseMessage response) => ReadNumber(response, "X-Cost-USD");
    internal static double? AudioSeconds(HttpResponseMessage response) => (double?)ReadNumber(response, "X-Audio-Seconds");
    internal static int? Characters(HttpResponseMessage response) => Header(response, "X-Characters") is { } value
        && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var count) ? count : null;
    private static decimal? ReadNumber(HttpResponseMessage response, string name) => Header(response, name) is { } value
        && decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && number >= 0 ? number : null;
    private static string? Header(HttpResponseMessage response, string name) => response.Headers.TryGetValues(name, out var values)
        ? values.FirstOrDefault() : (response as SpeechProviderResponse)?.ResponseHeaders?.GetValueOrDefault(name);
}
