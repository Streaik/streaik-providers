using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.Gnani;

public static class GnaniProviderRegistration
{
    public static IServiceCollection AddGnani(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, GnaniProvider.Id, "https://api.vachana.ai/");
        return services.AddProvider<GnaniProvider>(GnaniProvider.Id);
    }
}

internal sealed class GnaniProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, ISpeechProvider, IStreamingSpeechEventsProvider, ITranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "gnani";
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "text", "input", "stream", "stream_format", "response_format", "instructions", "x-api-key-id" };
    private static readonly HashSet<string> TranscriptionControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "file", "audio", "audio_file", "response_format", "stream", "x-api-key-id" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id))) yield break;
        await Task.CompletedTask;
        foreach (var (id, name) in new (string, string)[] { ("gnani-prisma-v2.5", "Prisma v2.5"), ("prisma-v3.0", "Prisma v3.0"),
            ("timbre-v2.5", "Timbre v2.5"), ("timbre-v3.0", "Timbre v3.0"), ("vachana-vc-v1", "Vachana Voice Clone") })
        {
            ct.ThrowIfCancellationRequested();
            yield return new() { Id = id, Name = name, OwnedBy = "Gnani", Type = IsSpeechModel(id) ? "speech" : "transcription" };
        }
    }

    public bool IsSpeechModel(string model) => model.ToLowerInvariant() is "timbre-v2.5" or "timbre-v3.0" or "vachana-vc-v1";
    public bool IsTranscriptionModel(string model) => model.ToLowerInvariant() is "gnani-prisma-v2.5" or "prisma-v2.5" or "prisma-v3.0";

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var plan = Plan(request.Model, request.Input, request.Voice, null, request.ResponseFormat, request.Speed, null,
            Read(Id, request.AdditionalProperties, SpeechControls));
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var outbound = NativeHttp.Post("api/v1/tts/inference", plan.Body, Auth(key), headers, Json, plan.Mime);
        var response = await NativeHttp.SendAsync(client, outbound, ct);
        try
        {
            var content = response.Content;
            var mime = content.Headers.ContentType?.MediaType;
            if (mime is null or "application/octet-stream") content.Headers.ContentType = new(plan.Mime);
            else if (!mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)) throw new JsonException("Gnani returned non-audio content.");
            if (content.Headers.ContentLength == 0) throw new IOException("Gnani returned empty audio.");
            return response;
        }
        catch { response.Dispose(); throw; }
    }

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeechEvents(Plan(request.Model, request.Input, request.Voice, null, request.ResponseFormat, request.Speed, null,
            Read(Id, request.AdditionalProperties, SpeechControls)), request.Model, request.Instructions, false, headers, ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Text is not { Length: > 0 } || request.Text.Any(part => part is not { Type: "text", Text: not null }))
            throw new ProviderRequestException("Gnani streaming speech requires text parts.");
        var options = ReadScoped(Id, request.ProviderOptions, SpeechControls);
        var partOptions = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var part in request.Text)
            foreach (var (name, value) in ReadScoped(Id, part.ProviderOptions, SpeechControls))
            {
                if (partOptions.TryGetValue(name, out var previous) && !JsonElement.DeepEquals(previous, value))
                    throw new ProviderRequestException("Gnani speech streaming requires consistent part options.");
                partOptions[name] = value;
            }
        foreach (var (name, value) in partOptions) options[name] = value;
        var voices = request.Text.Select(part => part.Voice).Append(request.Voice).Where(v => !string.IsNullOrWhiteSpace(v))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (voices.Length > 1) throw new ProviderRequestException("Gnani speech streaming requires one voice per request.");
        var plan = Plan(request.Model, string.Concat(request.Text.Select(part => part.Text)), voices.FirstOrDefault(), request.Language,
            request.OutputFormat?.Type, request.Speed, request.OutputFormat?.Rate, options);
        return SpeechEvents(plan, request.Model, request.Instructions, request.IncludeRawChunks == true, headers, ct);
    }

    private async IAsyncEnumerable<StreamingSpeechPart> SpeechEvents(SpeechPlan plan, string model, string? instructions, bool includeRaw,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var outbound = NativeHttp.Post("api/v1/tts/sse", plan.Body, Auth(key), headers, Json, "text/event-stream");
        using var response = await NativeHttp.SendAsync(client, outbound, ct);
        yield return new SpeechStreamStartPart { Warnings = string.IsNullOrWhiteSpace(instructions) ? [] : [new { type = "unsupported", feature = "instructions" }] };
        yield return new SpeechResponseMetadataPart { ModelId = model, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(response) };
        var heardAudio = false;
        await foreach (var (name, data) in NativeHttp.ReadNamedSseAsync(response, ct))
        {
            if (data == "[DONE]")
            {
                if (!heardAudio) throw new IOException("Gnani returned empty audio.");
                yield return new SpeechFinishPart();
                yield break;
            }
            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement;
            var type = name ?? String(root, "event") ?? String(root, "type");
            if (type == "error" || String(root, "status") == "error" || Property(root, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                throw new IOException("Gnani reported a speech stream error.");
            var safe = SafeResult(root, key);
            if (includeRaw) yield return new SpeechRawPart { RawValue = safe };
            if (String(root, "audio") is { Length: > 0 } audio)
            {
                if (!System.Buffers.Text.Base64.IsValid(audio)) throw new JsonException("Gnani returned invalid audio data.");
                heardAudio = true;
                yield return new SpeechAudioPart { Audio = audio, AudioFormat = new() { Type = plan.Mime, Rate = plan.Rate }, ProviderMetadata = Metadata(Id, safe) };
            }
            if (type == "complete")
            {
                if (!heardAudio) throw new IOException("Gnani returned empty audio.");
                yield return new SpeechFinishPart { ProviderMetadata = Metadata(Id, safe) };
                yield break;
            }
        }
        throw new IOException("Gnani did not send a terminal speech event.");
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Unsupported Gnani transcription model.", 422);
        var native = Read(Id, options, TranscriptionControls);
        var v3 = model.Equals("prisma-v3.0", StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(language))
            Set(native, "language_code", language.Length == 2 ? language.ToLowerInvariant() + "-IN" : language);
        if (!v3)
        {
            var selectedLanguage = Option(native, "language_code") ?? Option(native, "language");
            if (string.IsNullOrWhiteSpace(selectedLanguage)) throw new ProviderRequestException("Gnani Prisma v2.5 requires a language code.");
            foreach (var alias in native.Keys.Where(name => name.Equals("language", StringComparison.OrdinalIgnoreCase)).ToArray()) native.Remove(alias);
            Set(native, "language_code", selectedLanguage.Trim());
        }
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var outbound = new HttpRequestMessage(HttpMethod.Post, "stt/v3");
        using var form = new MultipartFormDataContent();
        var file = new StreamContent(audio);
        file.Headers.ContentType = MediaTypeHeaderValue.Parse(mediaType);
        form.Add(file, "audio_file", fileName);
        if (v3) form.Add(new StringContent("prisma-v3.0"), "model");
        foreach (var (name, value) in native)
        {
            if (name.Length == 0 || name.Any(c => char.IsControl(c) || c == '"')) throw new ProviderRequestException("Invalid Gnani field name.");
            form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);
        }
        outbound.Content = form;
        Auth(key)(outbound.Headers);
        NativeHttp.ApplyHeaders(outbound, headers);
        using var response = await NativeHttp.SendAsync(client, outbound, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        if (Property(raw, "success").ValueKind == JsonValueKind.False) throw new IOException("Gnani reported a transcription error.");
        var text = String(raw, "transcript") ?? throw new JsonException("Gnani returned no transcript.");
        return new() { Text = text, Language = String(raw, "detected_language_code") ?? String(raw, "language_code"),
            Segments = [], Warnings = [], ProviderMetadata = Metadata(Id, SafeResult(raw, key)),
            Response = new() { ModelId = model, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(response) } };
    }

    private SpeechPlan Plan(string model, string text, string? voice, string? language, string? format, double? speed, double? rate,
        Dictionary<string, JsonElement> body)
    {
        if (!IsSpeechModel(model) || string.IsNullOrWhiteSpace(text)) throw new ProviderRequestException("Gnani requires a speech model and text.");
        Set(body, "model", model.ToLowerInvariant());
        Set(body, "text", text);
        if (!string.IsNullOrWhiteSpace(voice)) Set(body, "voice", voice);
        if (!string.IsNullOrWhiteSpace(language)) Set(body, "language", language);
        if (speed is not null) Set(body, "speed", speed.Value);
        var audio = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (body.GetValueOrDefault("audio_config") is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } config)
        {
            if (config.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("Gnani audio_config must be an object.");
            foreach (var property in config.EnumerateObject()) audio[property.Name] = property.Value;
        }
        var container = format?.Trim().ToLowerInvariant() switch
        {
            null or "" => Option(audio, "container") ?? "wav",
            "mp3" or "mpeg" or "audio/mpeg" or "audio/mp3" => "mp3",
            "wav" or "wave" or "audio/wav" or "audio/x-wav" => "wav",
            "pcm" or "audio/pcm" or "raw" => "raw",
            "mulaw" => "mulaw",
            "alaw" => "alaw",
            _ => throw new ProviderRequestException("Unsupported Gnani speech output format.", 422)
        };
        Set(audio, "container", container);
        if (format?.Trim().ToLowerInvariant() is "pcm" or "audio/pcm") Set(audio, "encoding", "linear_pcm");
        if (rate is not null) Set(audio, "sample_rate", rate.Value);
        Set(body, "audio_config", audio);
        var mime = container switch { "wav" => "audio/wav", "mp3" => "audio/mpeg", "mulaw" => "audio/basic", "alaw" => "audio/alaw", _ => "audio/pcm" };
        if (rate is null && audio.GetValueOrDefault("sample_rate") is { ValueKind: JsonValueKind.Number } sampleRate && sampleRate.TryGetDouble(out var hz)) rate = hz;
        return new(body, mime, rate);
    }

    private static string? Option(Dictionary<string, JsonElement> options, string name)
        => options.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static Action<HttpRequestHeaders> Auth(string key) => outbound => outbound.Add("X-API-Key-ID", key);
    private sealed record SpeechPlan(Dictionary<string, JsonElement> Body, string Mime, double? Rate);
}
