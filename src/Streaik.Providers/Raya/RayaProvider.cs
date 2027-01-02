using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class RayaRegistration
{
    public static IServiceCollection AddRaya(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, RayaProvider.Id, "https://hub.getraya.app/");
        return services.AddProvider<RayaProvider>(RayaProvider.Id);
    }
}

internal sealed class RayaProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, ISpeechProvider, IStreamingSpeechEventsProvider, ITranscriptionProvider,
      INativeAudioTranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "raya";
    private const string Speech = "bakbak-tts";
    private const string Transcription = "bakbak-stt";
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase)
        { "input", "voice", "response_format", "stream_format", "instructions" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { Length: > 0 } key) yield break;
        await foreach (var model in StaticModelListing.ListAsync(Id, key, ct))
            if (model.Id is Speech or Transcription) yield return model;

        using var client = clients.CreateClient(Id);
        var result = await NativeHttp.GetAsync<JsonElement>(client, "v1/voices", Auth(key), ct);
        if (Property(result, "voices").ValueKind != JsonValueKind.Array) throw new JsonException("Raya did not return a voice list.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var voice in Array(Property(result, "voices")))
        {
            var model = String(voice, "model");
            var language = String(voice, "language");
            var id = String(voice, "id");
            if (model is not ("standard" or "m1") || !Segment(id) || !Segment(language)) continue;
            var route = $"{Speech}/{model}/{language}/{id}";
            if (seen.Add(route)) yield return new() { Id = route, Type = "speech", Tags = ["voice"], OwnedBy = "Raya",
                Name = $"{String(voice, "name") ?? id} · {language} · {model}" };
        }
    }

    private static bool Segment(string? value) => value is { Length: > 0 and <= 200 }
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    public bool IsSpeechModel(string model) => model == Speech || model.Split('/') is [Speech, "standard" or "m1", var lang, var voice]
        && Segment(lang) && Segment(voice);

    public bool IsTranscriptionModel(string model) => model == Transcription;

    private static Action<HttpRequestHeaders> Auth(string key) => headers => headers.Add("X-API-Key", key);
    private string Key() => RequiredKey(credentials, Id);

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = SpeechBody(request, false);
        using var client = clients.CreateClient(Id);
        var key = Key();
        using var outgoing = NativeHttp.Post("v1/text-to-speech", body, Auth(key), headers, Json, "audio/*");
        using var upstream = await NativeHttp.SendAsync(client, outgoing, ct);
        var configured = body.GetValueOrDefault("output_format");
        var encoding = Header(upstream, "X-Audio-Format") ?? String(configured, "encoding");
        var contentType = upstream.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
        var format = contentType switch
        {
            "audio/wav" or "audio/x-wav" or "audio/wave" => "wav",
            "audio/mpeg" or "audio/mp3" => "mp3",
            _ => Codec(encoding) ?? (contentType == "audio/pcm" ? "pcm" : throw new JsonException("Unknown Raya speech format."))
        };
        var mime = format switch
        {
            "wav" => "audio/wav", "mp3" => "audio/mpeg", "pcm" => "audio/pcm", "float32" => "audio/pcm-f32le",
            "g711_alaw" => "audio/pcma", "g711_ulaw" => "audio/basic", _ => throw new JsonException("Unknown Raya codec.")
        };
        var rate = SampleRate(upstream, configured);
        upstream.Content.Headers.ContentType = new(mime);
        var safe = HttpSpeechAudio.Headers(upstream, key);
        if (rate is { } hz && format is not ("wav" or "mp3"))
        {
            safe["X-Sample-Rate"] = hz.ToString(System.Globalization.CultureInfo.InvariantCulture);
            upstream.Content.Headers.ContentType.Parameters.Add(new("rate", safe["X-Sample-Rate"]));
        }
        return HttpSpeechAudio.Take(upstream, Id, safe, format, rate, Codec(encoding) is null ? null : encoding);
    }

    private static string? Header(HttpResponseMessage response, string name)
        => response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;

    private static int? SampleRate(HttpResponseMessage response, JsonElement configured)
    {
        if (Header(response, "X-Audio-Channels") is not (null or "1")) throw new JsonException("Expected mono Raya audio.");
        var value = Header(response, "X-Audio-Sample-Rate") ?? Property(configured, "sample_rate").ToString();
        if (string.IsNullOrEmpty(value)) return null;
        return int.TryParse(value, out var rate) && rate is 8000 or 16000 or 22050 or 24000
            ? rate : throw new JsonException("Invalid Raya sample rate.");
    }

    private static string? Codec(string? encoding) => encoding switch
    {
        "pcm_s16le" => "pcm", "pcm_f32le" => "float32", "pcm_mulaw" => "g711_ulaw", "pcm_alaw" => "g711_alaw", "mp3" => "mp3", _ => null
    };

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct) => StreamAsync(request, false, headers, ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var options = ReadScoped(Id, request.ProviderOptions, SpeechControls);
        if (request.Language is { } language) Set(options, "language", language);
        if (!options.ContainsKey("output_format") && request.OutputFormat is { } format)
            Set(options, "output_format", Format(format.Type, true, format.Rate));
        var voices = request.Text.Select(part => part.Voice ?? request.Voice).Distinct().ToArray();
        if (voices.Length > 1 || request.Text.Any(part => part.ProviderOptions?.Count > 0))
            throw new ProviderRequestException("Raya HTTP streaming uses one voice and configuration per request.", 422);
        return StreamAsync(new() { Model = request.Model, Input = string.Concat(request.Text.Select(part => part.Text)),
            Voice = voices.FirstOrDefault(), Speed = request.Speed, AdditionalProperties = options }, request.IncludeRawChunks == true, headers, ct);
    }

    private Dictionary<string, JsonElement> SpeechBody(AudioSpeechRequest request, bool streaming)
    {
        if (!IsSpeechModel(request.Model) || string.IsNullOrWhiteSpace(request.Input))
            throw new ProviderRequestException("Raya requires a speech model and nonempty text.", 422);
        var fields = Read(Id, request.AdditionalProperties, SpeechControls, legacyMetadata: true);
        if (request.Model.Split('/') is [Speech, var model, var lang, var voice])
        {
            Set(fields, "model", model);
            Set(fields, "language", lang);
            Set(fields, "voice_id", voice);
        }
        else if (request.Voice is { Length: > 0 } nativeVoice && !fields.ContainsKey("voice_id")) Set(fields, "voice_id", nativeVoice);

        if (fields.GetValueOrDefault("language").ValueKind != JsonValueKind.String
            || fields.GetValueOrDefault("voice_id").ValueKind != JsonValueKind.String)
            throw new ProviderRequestException("Choose a Raya voice from discovery or supply a native voice ID and language.", 422);
        Set(fields, "text", request.Input);
        if (request.Speed is { } speed) Set(fields, "speed", speed);
        if (!fields.ContainsKey("output_format") && request.ResponseFormat is { } format)
            Set(fields, "output_format", Format(format, streaming));
        return fields;
    }

    private static Dictionary<string, object> Format(string type, bool streaming, double? rate = null)
    {
        var (container, encoding) = type switch
        {
            "mp3" or "audio/mpeg" => ("mp3", (string?)null),
            "wav" or "audio/wav" => (streaming ? "raw" : "wav", "pcm_s16le"),
            "pcm" or "audio/pcm" or "audio/L16" => ("raw", "pcm_s16le"),
            "pcm_f32le" => ("raw", "pcm_f32le"),
            "mulaw" or "audio/basic" => ("raw", "pcm_mulaw"),
            "alaw" => ("raw", "pcm_alaw"),
            _ => throw new ProviderRequestException("Unsupported Raya speech output format.", 422)
        };
        var format = new Dictionary<string, object> { ["container"] = container };
        if (encoding is not null) format["encoding"] = encoding;
        if (rate is 8000 or 16000 or 22050 or 24000) format["sample_rate"] = (int)rate.Value;
        else if (rate is not null) throw new ProviderRequestException("Unsupported Raya speech sample rate.", 422);
        return format;
    }

    private async IAsyncEnumerable<StreamingSpeechPart> StreamAsync(AudioSpeechRequest request, bool raw,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var fields = SpeechBody(request, true);
        using var client = clients.CreateClient(Id);
        using var outgoing = NativeHttp.Post("v1/text-to-speech/stream", fields, Auth(Key()), headers, Json, "text/event-stream");
        using var response = await NativeHttp.SendAsync(client, outgoing, ct);
        var configured = fields.GetValueOrDefault("output_format");
        var encoding = Header(response, "X-Audio-Format") ?? String(configured, "encoding") ?? "pcm_f32le";
        var rate = SampleRate(response, configured) ?? 24000;
        var codec = Codec(encoding) ?? throw new JsonException("Raya returned an unknown audio encoding.");
        yield return new SpeechStreamStartPart { Warnings = [] };
        var audio = false;
        await foreach (var (eventName, data) in NativeHttp.ReadNamedSseAsync(response, ct))
        {
            using var json = JsonDocument.Parse(data);
            var frame = json.RootElement.Clone();
            if (raw) yield return new SpeechRawPart { RawValue = frame };
            switch (eventName ?? String(frame, "type"))
            {
                case "chunk":
                    var encoded = String(frame, "data");
                    if (encoded is not { Length: > 0 } || !System.Buffers.Text.Base64.IsValid(encoded))
                        throw new JsonException("Raya returned invalid speech audio.");
                    audio = true;
                    yield return new SpeechAudioPart { Audio = encoded, AudioFormat = new() { Type = codec, Rate = rate },
                        ProviderMetadata = Metadata(Id, new { encoding, audioFormat = codec, sampleRate = rate, channels = 1, step_time = Property(frame, "step_time").ValueKind == JsonValueKind.Number
                            ? Property(frame, "step_time").GetDouble() : (double?)null }) };
                    break;
                case "done" when audio && Property(frame, "done").ValueKind == JsonValueKind.True:
                    yield return new SpeechFinishPart { ProviderMetadata = Metadata(Id, frame) };
                    yield break;
                case "error":
                    throw new IOException("Raya reported a speech stream error.");
            }
        }
        throw new IOException("Raya speech stream ended without a completed audio result.");

    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Unknown Raya transcription model.", 422);
        if (mediaType.Split(';')[0].Trim().ToLowerInvariant() is not ("audio/wav" or "audio/x-wav" or "audio/wave" or "audio/vnd.wave")
            && !fileName.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
            throw new ProviderRequestException("Raya batch transcription accepts WAV audio only.", 415);
        var fields = Read(Id, options, new HashSet<string>(StringComparer.OrdinalIgnoreCase), legacyMetadata: true);
        if (language is null && fields.GetValueOrDefault("language") is { ValueKind: JsonValueKind.String } code) language = code.GetString();
        using var form = new MultipartFormDataContent();
        AddFile(form, "file", audio, "audio/wav", fileName);
        if (!string.IsNullOrWhiteSpace(language)) form.Add(new StringContent(language), "language");
        var key = Key();
        using var client = clients.CreateClient(Id);
        using var outgoing = new HttpRequestMessage(HttpMethod.Post, "transcribe") { Content = form };
        Auth(key)(outgoing.Headers);
        NativeHttp.ApplyHeaders(outgoing, headers);
        using var response = await NativeHttp.SendAsync(client, outgoing, ct);
        var body = SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key);
        if (String(body, "status") != "success" || String(body, "transcript") is not { } text)
            throw new JsonException("Raya did not return a successful transcription.");
        return new() { Text = text, Language = language, ProviderMetadata = Metadata(Id, body),
            Response = new() { ModelId = model, Timestamp = DateTime.UtcNow, Body = body, Headers = NativeHttp.SafeResponseMetadataHeaders(response) } };
    }

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request["stream"].ToString() is not ("" or "false")) throw new ProviderRequestException("Raya supports batch transcription only.", 422);
        var format = request["response_format"].ToString();
        if (format is not ("" or "json" or "text")) throw new ProviderRequestException("Raya does not return caption timestamps.", 422);
        if (request.Files.Count != 1 || request.Files.GetFile("file") is not { Length: > 0 } file)
            throw new ProviderRequestException("Raya requires one nonempty WAV file.", 422);
        await using var audio = file.OpenReadStream();
        var result = await TranscribeAsync(model, audio, file.ContentType, file.FileName, request["language"].FirstOrDefault(), null, headers, ct);
        return new(HttpStatusCode.OK) { Content = format == "text" ? new StringContent(result.Text, Encoding.UTF8, "text/plain")
            : new StringContent(JsonSerializer.Serialize(new { text = result.Text, transcript = result.Text, status = "success" }, Json), Encoding.UTF8, "application/json") };
    }
}
