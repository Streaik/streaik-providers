using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Core.Models;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.BreadTTS;

public static class BreadTTSRegistration
{
    public static IServiceCollection AddBreadTTS(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, BreadTTSProvider.Id, "https://api.breadtts.com/v1/");
        return services.AddProvider<BreadTTSProvider>(BreadTTSProvider.Id, "Idempotency-Key", "X-Session-Id");
    }
}

public sealed class BreadTTSProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IStreamingSpeechEventsProvider, ISpeechProvider, ITranscriptionProvider,
      INativeAudioTranscriptionProvider, IRealtimeTokenProvider, IChatAudioRoutingProvider
{
    public const string Id = "breadtts";
    private const string Stt = "bread-stt-1";
    private const string Socket = "wss://api.breadtts.com/v1/audio/transcriptions/stream";
    private const string Transcriptions = "audio/transcriptions";
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase) { "model", "input" };
    private static readonly HashSet<string> FileControls = new(StringComparer.OrdinalIgnoreCase) { "model", "file", "stream" };
    private static readonly string[] MediaHeaders = ["X-Model", "X-Voice-Id", "X-Billable-Characters", "X-Billed-Characters", "X-Cold-Start",
        "X-Audio-Duration-Ms", "X-Cost-USD", "X-Balance-USD", "X-Premium-Path", "X-Ignored-Parameters", "X-Stream-Id", "X-Seed",
        "X-Resumed-From", "X-Sample-Rate"];

    public bool IsSpeechModel(string model) => model is "bread-1" or "bread-premium-2" or "tts-1" or "tts-1-hd" or "gpt-4o-mini-tts";
    public bool IsTranscriptionModel(string model) => model is Stt or "whisper-1" or "gpt-4o-transcribe" or "gpt-4o-mini-transcribe";

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { Length: > 0 } key) yield break;
        using var client = clients.CreateClient(Id);
        var result = await NativeHttp.GetAsync<JsonElement>(client, "models", NativeHttp.Bearer(key), ct);
        var rows = result.ValueKind == JsonValueKind.Array ? result : Property(result, "data");
        if (rows.ValueKind == JsonValueKind.Undefined) rows = Property(result, "models");
        if (rows.ValueKind != JsonValueKind.Array) throw new JsonException("BreadTTS did not return a model list.");
        foreach (var row in rows.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            var id = String(row, "id");
            if (id is not ("bread-1" or "bread-premium-2" or Stt)) continue;
            var model = NativeMediaOptions.SafeResult(row, key).Deserialize<Model>(Json) ?? throw new JsonException();
            model.Type = id == Stt ? "transcription" : "speech";
            if (id == Stt) model.Tags = (model.Tags ?? []).Concat(["realtime", "realtime-token", "transcription-file"]).Distinct().ToArray();
            yield return model;
        }
    }

    public async Task<RealtimeTokenResponse> CreateRealtimeTokenAsync(string model, RealtimeTokenRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (model != Stt) throw new ProviderRequestException("Select BreadTTS bread-stt-1 for live transcription.");
        RealtimeOptions.ValidateNativeConfig(request.SessionConfig);
        var options = RealtimeOptions.Read(request, Id);
        if (options.Any(field => field.Key != "session_id") || options.TryGetPropertyValue("session_id", out var session)
            && (session is not JsonValue value || !value.TryGetValue<string>(out var sessionId) || !SessionId(sessionId)))
            throw new ProviderRequestException("BreadTTS token options support a valid session_id only.");

        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var raw = await NativeHttp.PostAsync<JsonObject, JsonElement>(client, "realtime/token", options, NativeHttp.Bearer(key), headers, Json, ct);
        var token = RealtimeOptions.Required(raw, "token", key);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (token.Length is < 4 or > 4096 || !token.StartsWith("rt_", StringComparison.Ordinal) || !token.All(TokenCharacter)
            || Property(raw, "expires_at") is not { ValueKind: JsonValueKind.Number } expires || !expires.TryGetInt64(out var expiry)
            || expiry <= now || expiry > now + 65)
            throw new JsonException("BreadTTS returned an invalid realtime credential.");

        // The upstream ready-to-use URL can contain the single-use token in the query.
        // Return a credential-free URL and let clients authenticate via the documented subprotocol.
        var url = options["session_id"] is JsonValue held ? $"{Socket}?session_id={Uri.EscapeDataString(held.GetValue<string>())}" : Socket;
        return new() { Token = token, ExpiresAt = expiry, Url = url };
    }

    public Task<HttpResponseMessage> SpeakNativeAsync(string model, JsonElement body, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = body.EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.OrdinalIgnoreCase);
        var input = Property(body, "input");
        if (input.ValueKind != JsonValueKind.String && (input.ValueKind != JsonValueKind.Array || input.GetArrayLength() == 0
            || input.EnumerateArray().Any(part => part.ValueKind != JsonValueKind.String)))
            throw new ProviderRequestException("BreadTTS input must be text or an array of text chunks.");
        var payload = NativeMediaOptions.Read(Id, fields, SpeechControls);
        NativeMediaOptions.Set(payload, "model", model);
        payload["input"] = input;
        return SendSpeechAsync(model, payload, headers, ct);
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = SpeechPayload(request);
        RequireBytes(payload);
        using var upstream = await SendSpeechAsync(request.Model, payload, headers, ct);
        var info = ResponseHeaders(upstream);
        var content = upstream.Content;
        var result = new SpeechProviderResponse(content, Metadata(info, format: Format(payload))) { StatusCode = upstream.StatusCode };
        upstream.Content = null;
        return result;
    }

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeechEvents(request, null, null, headers, ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Text is not { Length: > 0 } || request.Text.Any(part => part is null || part.Type != "text" || part.Text is null || part.ProviderOptions is not null)
            || request.Text.Select(part => part.Voice ?? request.Voice).Distinct().Count() != 1)
            throw new ProviderRequestException("BreadTTS streaming speech requires text parts with one voice and no per-part options.");
        return SpeechEvents(new() { Model = request.Model, Input = string.Concat(request.Text.Select(part => part.Text)),
            Voice = request.Text[0].Voice ?? request.Voice, ResponseFormat = request.OutputFormat?.Type, Speed = request.Speed,
            Instructions = request.Instructions, AdditionalProperties = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, SpeechControls) },
            request.OutputFormat?.Rate, request.Language, headers, ct);
    }

    private async IAsyncEnumerable<StreamingSpeechPart> SpeechEvents(AudioSpeechRequest request, double? rate, string? language,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var fields = SpeechPayload(request);
        RequireBytes(fields);
        fields.Remove("stream_format");
        NativeMediaOptions.Set(fields, "stream", true);
        if (rate is { } sampleRate) NativeMediaOptions.Set(fields, "sample_rate", sampleRate);
        using var upstream = await SendSpeechAsync(request.Model, fields, headers, ct);
        var format = Format(fields);
        var info = ResponseHeaders(upstream);
        var warnings = new List<object>();
        if (!string.IsNullOrWhiteSpace(language)) warnings.Add(new { type = "unsupported", feature = "language" });
        if (info.ContainsKey("X-Ignored-Parameters") && fields.ContainsKey("instructions")) warnings.Add(new { type = "ignored", feature = "instructions" });
        var fallbackRate = Number(JsonSerializer.SerializeToElement(fields, Json), "sample_rate") ?? 24000;
        var audioFormat = new AudioFormat { Type = format, Rate = (double?)IntHeader(info, "X-Sample-Rate") ?? (format == "pcm" ? fallbackRate : (double?)null) };
        await using var audio = await upstream.Content.ReadAsStreamAsync(ct);
        var chunk = new byte[16384];
        var size = await audio.ReadAsync(chunk, ct);
        if (size == 0) throw new IOException("BreadTTS returned no speech audio.");
        yield return new SpeechStreamStartPart { Warnings = warnings };
        yield return new SpeechResponseMetadataPart { ModelId = request.Model, Timestamp = DateTime.UtcNow, Headers = info };
        do { yield return new SpeechAudioPart { Audio = Convert.ToBase64String(chunk, 0, size), AudioFormat = audioFormat }; }
        while ((size = await audio.ReadAsync(chunk, ct)) > 0);
        yield return new SpeechFinishPart { Usage = new() { InputCharacters = IntHeader(info, "X-Billable-Characters") }, ProviderMetadata = Metadata(info, format: format) };
    }

    private Task<HttpResponseMessage> SendSpeechAsync(string model, Dictionary<string, JsonElement> payload,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(model)) throw new ProviderRequestException("Select a BreadTTS speech model.", 422);
        return PostAsync("audio/speech", JsonContent.Create(payload, options: Json), headers, ct);
    }

    private static Dictionary<string, JsonElement> SpeechPayload(AudioSpeechRequest request)
    {
        var fields = NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechControls);
        NativeMediaOptions.Set(fields, "model", request.Model);
        NativeMediaOptions.Set(fields, "input", request.Input);
        if (request.Voice is { } voice) NativeMediaOptions.Set(fields, "voice", voice);
        if (request.ResponseFormat is { } format) NativeMediaOptions.Set(fields, "response_format", format == "pcm16" ? "pcm" : format);
        if (request.Speed is { } speed) NativeMediaOptions.Set(fields, "speed", speed);
        if (request.Instructions is { } instructions) NativeMediaOptions.Set(fields, "instructions", instructions);
        if (request.StreamFormat is { } stream) NativeMediaOptions.Set(fields, "stream_format", stream);
        fields.Remove("language"); // BreadTTS detects language from text.
        fields.TryAdd("include_cost", JsonSerializer.SerializeToElement(true));
        return fields;
    }

    private static void RequireBytes(Dictionary<string, JsonElement> fields)
    {
        if (fields.TryGetValue("delivery", out var delivery) && (delivery.ValueKind != JsonValueKind.String || delivery.GetString() != "bytes"))
            throw new ProviderRequestException("Use /v1/audio/speech for BreadTTS JSON or URL delivery.", 422);
    }

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        RequireFileModel(model);
        if (request["stream"] == "true") throw new ProviderRequestException("Use the BreadTTS WebSocket for live transcription.", 422);
        var file = request.Files.GetFile("file") ?? throw new ProviderRequestException("An audio file is required.");
        using var form = new MultipartFormDataContent();
        AddFile(form, "file", file);
        form.Add(new StringContent(model), "model");
        foreach (var (name, values) in request)
            if (!FileControls.Contains(name))
                foreach (var value in values) form.Add(new StringContent(value ?? ""), name);
        return await PostAsync(Transcriptions, form, headers, ct);
    }

    public async Task<HttpResponseMessage> TranscribeRawAsync(string model, IQueryCollection query, Stream audio, string mediaType, long length,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        RequireFileModel(model);
        if (query["stream"] == "true") throw new ProviderRequestException("Use the BreadTTS WebSocket for live transcription.", 422);
        var parameters = query.Where(field => !FileControls.Contains(field.Key)).SelectMany(field => field.Value.Select(value =>
            KeyValuePair.Create<string, string?>(field.Key, value))).Append(KeyValuePair.Create<string, string?>("model", model));
        using var content = new StreamContent(audio);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(mediaType);
        content.Headers.ContentLength = length;
        return await PostAsync(Transcriptions + QueryString.Create(parameters), content, headers, ct);
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        RequireFileModel(model);
        var fields = NativeMediaOptions.Read(Id, options, FileControls);
        if (language is { Length: > 0 }) NativeMediaOptions.Set(fields, "language", language);
        fields.TryAdd("response_format", JsonSerializer.SerializeToElement("verbose_json"));
        if (fields["response_format"].ToString() is not ("json" or "verbose_json" or "text"))
            throw new ProviderRequestException("Use /v1/audio/transcriptions for BreadTTS subtitle delivery.", 422);
        using var form = new MultipartFormDataContent();
        AddFile(form, "file", audio, mediaType, fileName);
        form.Add(new StringContent(model), "model");
        foreach (var (name, value) in fields)
        {
            if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) continue;
            if (name is "timestamp_granularities[]" or "timestamp_granularities")
            {
                foreach (var item in value.ValueKind == JsonValueKind.Array ? Array(value) : [value]) Add("timestamp_granularities[]", item);
            }
            else Add(name, value);
        }
        using var response = await PostAsync(Transcriptions, form, headers, ct);
        var raw = fields["response_format"].ToString() == "text"
            ? JsonSerializer.SerializeToElement(await response.Content.ReadAsStringAsync(ct)) : await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var text = raw.ValueKind == JsonValueKind.String ? raw.GetString()! : String(raw, "text") ?? throw new JsonException("BreadTTS returned no transcript.");
        var safe = NativeMediaOptions.SafeResult(raw, RequiredKey(credentials, Id));
        var info = ResponseHeaders(response);
        return new() { Text = text, Language = String(raw, "language"), DurationInSeconds = Number(raw, "duration") ?? IntHeader(info, "X-Audio-Duration-Ms") / 1000d,
            Segments = Array(Property(raw, "segments")).Select(part => new TranscriptionSegment { Text = String(part, "text") ?? "",
                StartSecond = Number(part, "start") ?? 0, EndSecond = Number(part, "end") ?? 0 }).ToArray(),
            ProviderMetadata = Metadata(info, safe), Response = new() { ModelId = model, Body = safe, Headers = info, Timestamp = DateTime.UtcNow } };

        void Add(string name, JsonElement value) => form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);
    }

    private void RequireFileModel(string model)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Select a BreadTTS transcription model.", 422);
    }

    private async Task<HttpResponseMessage> PostAsync(string path, HttpContent body, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using (body)
        using (var client = clients.CreateClient(Id))
            return await SendAsync(client, HttpMethod.Post, path, body, "Bearer", RequiredKey(credentials, Id), headers, ct);
    }

    public static Dictionary<string, string> ResponseHeaders(HttpResponseMessage response, bool nativeSpeech = false)
    {
        var result = NativeHttp.SafeResponseMetadataHeaders(response);
        foreach (var name in nativeSpeech ? MediaHeaders.Append("X-Resume-Token") : MediaHeaders)
            if (response.Headers.TryGetValues(name, out var values)) result[name] = string.Join(", ", values);
        return result;
    }

    private static Dictionary<string, JsonElement> Metadata(Dictionary<string, string> headers, JsonElement? raw = null, string? format = null)
    {
        var result = NativeMediaOptions.Metadata(Id, new { headers, raw, audioFormat = format });
        if (decimal.TryParse(headers.GetValueOrDefault("X-Cost-USD"), NumberStyles.Number, CultureInfo.InvariantCulture, out var cost) && cost >= 0)
            result["gateway"] = JsonSerializer.SerializeToElement(new { cost });
        return result;
    }

    private static bool SessionId(string? value) => value is { Length: > 5 and <= 256 } && value.StartsWith("sess_", StringComparison.Ordinal)
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    private static bool TokenCharacter(char c) => char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c);
    private static string Format(Dictionary<string, JsonElement> fields) => fields.TryGetValue("response_format", out var format) ? format.ToString() : "mp3";
    private static int? IntHeader(Dictionary<string, string> headers, string name) => int.TryParse(headers.GetValueOrDefault(name), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;
    private static double? Number(JsonElement raw, string name) => Property(raw, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out var n) ? n : null;
}
