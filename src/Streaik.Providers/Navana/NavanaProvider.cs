using System.Globalization;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.Navana;

public static class NavanaRegistration
{
    public static IServiceCollection AddNavana(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, NavanaProvider.Id, "https://tts.navana.ai/");
        ProviderServiceCollectionExtensions.AddClient(services, NavanaProvider.AsrClient, "https://stt.navana.ai/");
        return services.AddProvider<NavanaProvider>(NavanaProvider.Id, "X-Request-Id");
    }
}

internal sealed class NavanaProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IStreamingSpeechProvider, ITranscriptionProvider, IStreamingTranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "navana", AsrClient = "navana-stt";
    private const string Speech = "tts";
    // Navana's official STT model and TTS voice/language tables, not a discovery API.
    private static readonly (string Code, string Name)[] Languages = [("bn", "Bengali"), ("en", "English"), ("gu", "Gujarati"),
        ("hi", "Hindi"), ("kn", "Kannada"), ("ml", "Malayalam"), ("mr", "Marathi"), ("or", "Odia"), ("ta", "Tamil"), ("te", "Telugu")];
    private static readonly string[] Voices = ["default_female", "achu", "ammu", "anirban", "ann", "arasi", "ayesha", "basava", "basheer", "bhavana",
        "bijay", "bimla", "champa", "chhotu", "elango", "faizal", "falguni", "flavia", "gurdeep", "harleen", "imran", "ipsita", "jayita", "jessy",
        "kannan", "kayal", "kishan", "mahadevi", "malar", "maria", "merin", "mukta", "murugan", "nasrin", "nayeema", "netra", "nila", "ponni",
        "porkavi", "rukhiya", "rukhsana", "savio", "selvi", "shabnam", "sharon", "shikha", "shivanna", "srinu", "sulaiman", "tanaji", "temjen",
        "vanaja", "vetri", "xavier", "yasmin", "zoya"];
    private static readonly HashSet<string> SpeechReserved = new(StringComparer.OrdinalIgnoreCase) { "model", "text", "input", "language", "stream", "stream_format", "response_format" };
    private static readonly HashSet<string> AsrReserved = new(StringComparer.OrdinalIgnoreCase) { "model", "file", "audio_file", "audio", "language", "stream", "response_format" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { Length: > 0 }) yield break;
        yield return Card(Speech, "Navana Text-to-Speech", "speech");
        foreach (var (code, name) in Languages.Append(("hi-en", "Hinglish")))
        {
            ct.ThrowIfCancellationRequested();
            yield return Card(code == "or" ? "or-general-v3-8khz" : $"{code}-banking-v2-8khz", $"Navana Transcription · {name}", "transcription");
        }
        foreach (var voice in Voices) yield return Card($"{Speech}/{voice}", $"Navana Speech · {voice}", "speech", ["voice"]);
    }

    private static Model Card(string model, string name, string type, string[]? tags = null)
        => new() { Id = model, Name = name, Type = type, Tags = tags, OwnedBy = "Navana" };

    public bool IsSpeechModel(string model) => model == Speech || model.StartsWith(Speech + "/", StringComparison.Ordinal) && model[4..] is { Length: > 0 } voice && !voice.Contains('/');
    public bool IsTranscriptionModel(string model) => model.Length > 0 && !model.Contains('/') && !IsSpeechModel(model);

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("Select a Navana speech model.", 422);
        if (string.IsNullOrWhiteSpace(request.Input) || request.Input.EnumerateRunes().Count() > 10_000)
            throw new ProviderRequestException("Navana speech requires 1–10,000 Unicode characters.", 422);
        var fields = Read(Id, request.AdditionalProperties, SpeechReserved, legacyMetadata: true);
        var explicitNative = fields.ContainsKey("output_format");
        var output = request.ResponseFormat?.ToLowerInvariant();
        var wrap = output is "wav" or "wave" || output is null && !explicitNative;
        var rateHint = fields.Remove("sample_rate", out var rateValue) ? rateValue.ToString() : "24000";
        if (!explicitNative)
        {
            var sampleEncoding = output switch
            {
                null or "wav" or "wave" => null, "pcm" or "pcm16" or "pcm_s16le" => "pcm16", "float32" => "float32",
                _ => throw new ProviderRequestException("Navana supports WAV wrapping, pcm16 or float32 output.", 422)
            };
            if (sampleEncoding is not null || rateHint != "24000") Set(fields, "output_format", $"{rateHint}:{sampleEncoding ?? "float32"}");
        }
        var requestId = fields.Remove("request_id", out var requestIdValue) && requestIdValue.ValueKind == JsonValueKind.String ? requestIdValue.GetString() : null;
        if (request.Model != Speech) Set(fields, "voice", request.Model[4..]);
        else DefaultText(fields, "voice", request.Voice);
        if (request.Speed is { } speed) fields.TryAdd("speed", JsonSerializer.SerializeToElement(speed));
        Set(fields, "text", request.Input);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var outbound = new HttpRequestMessage(HttpMethod.Post, "tts/bytes") { Content = JsonContent.Create(fields) };
        outbound.Headers.Add("X-API-Key", key);
        if (requestId is { Length: > 0 and <= 64 } && requestId.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or ':' or '-'))
            outbound.Headers.Add("X-Request-Id", requestId);
        NativeHttp.ApplyHeaders(outbound, headers);
        using var response = await NativeHttp.SendAsync(client, outbound, ct);
        if (response.Content.Headers.ContentLength == 0 || response.Content.Headers.ContentType?.MediaType is { } mime
            && mime != "application/octet-stream" && !mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Navana did not return audio.");
        var native = HttpSpeechAudio.Headers(response, key, "X-Sample-Rate", "X-Encoding", "X-Audio-Duration-Ms", "X-Romanized-Applied");
        var value = native.GetValueOrDefault("X-Encoding");
        if (!int.TryParse(native.GetValueOrDefault("X-Sample-Rate"), NumberStyles.None, CultureInfo.InvariantCulture, out var rate)
            || rate is not (8000 or 16000 or 24000) || value is not ("pcm16" or "float32"))
            throw new IOException("Navana did not report a supported sample rate and encoding.");
        var replacement = wrap ? await HttpSpeechAudio.WaveAsync(response.Content, rate, value, ct) : null;
        if (!wrap) response.Content.Headers.ContentType = new($"audio/{(value == "pcm16" ? "pcm" : "pcm-f32le")}")
            { Parameters = { new("rate", rate.ToString(CultureInfo.InvariantCulture)), new("channels", "1") } };
        return HttpSpeechAudio.Take(response, Id, native, wrap ? "wav" : value == "pcm16" ? "pcm" : "float32", rate, value, replacement);
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Select a Navana transcription model.", 422);
        var fields = Read(Id, options, AsrReserved, legacyMetadata: true);
        Set(fields, "model", model);
        if (!fields.TryGetValue("transaction_id", out var transaction)) Set(fields, "transaction_id", Guid.NewGuid().ToString());
        else if (transaction.ValueKind != JsonValueKind.String || !Guid.TryParse(transaction.GetString(), out _))
            throw new ProviderRequestException("Navana transaction_id must be a UUID.", 422);
        using var form = new MultipartFormDataContent();
        AddFields(form, ToObject(fields));
        var (mime, extension) = HttpFileTranscription.FileType(mediaType);
        AddFile(form, "audio_file", audio, mime, string.IsNullOrWhiteSpace(fileName) || string.IsNullOrEmpty(Path.GetExtension(fileName)) ? "audio." + extension : fileName);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(AsrClient);
        using var outbound = new HttpRequestMessage(HttpMethod.Post, "api/transcribe") { Content = form };
        outbound.Headers.Add("X-Api-Key", key);
        NativeHttp.ApplyHeaders(outbound, headers);
        using var response = await NativeHttp.SendAsync(client, outbound, ct);
        var raw = SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key);
        if (String(raw, "status") == "error") throw new ProviderRequestException(String(raw, "message") ?? String(raw, "error") ?? "Navana transcription failed.", 502);
        var lang = model.EndsWith("-banking-v2-8khz", StringComparison.Ordinal) ? model[..^"-banking-v2-8khz".Length]
            : model == "or-general-v3-8khz" ? "or" : null;
        var responseHeaders = HttpSpeechAudio.Headers(response, key);
        return new() { Text = String(raw, "text") ?? throw new JsonException("Navana returned no transcript."), Language = lang,
            ProviderMetadata = HttpFileTranscription.Metadata(Id, raw, responseHeaders, fields["transaction_id"].GetString()),
            Response = new() { Timestamp = DateTime.UtcNow, ModelId = model, Body = raw, Headers = responseHeaders } };
    }

    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct) => HttpFileTranscription.StreamAsync(this, request, headers, ct);

    private static void DefaultText(Dictionary<string, JsonElement> fields, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)) fields.TryAdd(name, JsonSerializer.SerializeToElement(value));
    }
}
