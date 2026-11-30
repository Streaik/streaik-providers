using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Respeecher;

public static class RespeecherProviderRegistration
{
    public static IServiceCollection AddRespeecher(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, RespeecherProvider.Id, "https://api.respeecher.com/v1/public/tts/");
        return services.AddProvider<RespeecherProvider>(RespeecherProvider.Id);
    }
}

internal sealed class RespeecherProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, ISpeechProvider, IStreamingSpeechEventsProvider, IChatAudioRoutingProvider
{
    internal const string Id = "respeecher";
    private const int SampleRate = 24000;
    private const int MediaLimit = 25 * 1024 * 1024;
    private static readonly string[] ModelPaths = ["en-rt", "ua-rt", "ar-rt", "de-rt", "pt-br-rt"];
    private static readonly HashSet<string> Controlled = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "input", "text", "transcript", "stream", "stream_format", "response_format", "speed", "instructions", "language"
    };

    public bool IsSpeechModel(string model) => ModelPaths.Contains(model.Split('/', 2)[0], StringComparer.Ordinal) && model.Contains('/');
    public bool IsTranscriptionModel(string model) => false;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var anySuccess = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        ExceptionDispatchInfo? firstFailure = null;
        foreach (var path in ModelPaths)
        {
            ct.ThrowIfCancellationRequested();
            List<Model> voices = [];
            try
            {
                var body = await NativeHttp.GetAsync<JsonElement>(client, $"{path}/voices", headers => headers.Add("X-API-Key", key), ct);
                if (body.ValueKind != JsonValueKind.Array) throw new JsonException("Expected a Respeecher voices array.");
                foreach (var voice in body.EnumerateArray())
                {
                    var id = String(voice, "id");
                    if (string.IsNullOrWhiteSpace(id)) throw new JsonException("Expected a Respeecher voice ID.");
                    voices.Add(new() { Id = $"{path}/{id}", Name = String(voice, "full_name") ?? id, OwnedBy = "Respeecher", Type = "speech" });
                }
                anySuccess = true;
            }
            catch (Exception error) when (!ct.IsCancellationRequested && error is
                (HttpRequestException { StatusCode: not HttpStatusCode.Unauthorized and not HttpStatusCode.Forbidden } or JsonException or OperationCanceledException))
            {
                firstFailure ??= ExceptionDispatchInfo.Capture(error);
                continue;
            }
            foreach (var voice in voices)
                if (seen.Add(voice.Id)) yield return voice;
        }
        ct.ThrowIfCancellationRequested();
        if (!anySuccess) firstFailure?.Throw();
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var plan = Build(request, NativeMediaOptions.Read(Id, request.AdditionalProperties, Controlled), streaming: false,
            language: request.AdditionalProperties?.ContainsKey("language") == true);
        using var client = clients.CreateClient(Id);
        using var response = await SendAsync(client, plan, headers, ct);
        var mime = response.Content.Headers.ContentType?.MediaType;
        if (mime is not (null or "audio/wav" or "audio/x-wav" or "audio/wave" or "application/octet-stream"))
            throw new IOException("Respeecher did not return WAV audio.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var audio = new ByteArrayContent(Convert.FromBase64String(await BoundedBase64Async(stream, MediaLimit, ct)));
        audio.Headers.ContentType = new("audio/wav");
        return new SpeechProviderResponse(audio, NativeMediaOptions.Metadata(Id, new { headers = NativeHttp.SafeResponseMetadataHeaders(response) }));
    }

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => StreamAsync(request.Model, Build(request, NativeMediaOptions.Read(Id, request.AdditionalProperties, Controlled), streaming: true,
            language: request.AdditionalProperties?.ContainsKey("language") == true), headers, raw: false, ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Text is not { Length: > 0 } || request.Text.Any(part => part is null || part.Type != "text" || part.Text is null || part.ProviderOptions is not null))
            throw new ProviderRequestException("Respeecher streaming requires text parts without per-part provider options.");
        if (request.OutputFormat?.Rate is { } rate && rate != SampleRate)
            throw new ProviderRequestException("Respeecher PCM streaming uses a 24000 Hz sample rate.", 422);
        var audio = new AudioSpeechRequest { Model = request.Model, Input = string.Concat(request.Text.Select(part => part.Text)),
            ResponseFormat = request.OutputFormat?.Type, Instructions = request.Instructions, Speed = request.Speed };
        return StreamAsync(request.Model, Build(audio, NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, Controlled), streaming: true,
            language: request.Language is not null), headers, request.IncludeRawChunks == true, ct);
    }

    private sealed record Plan(string Path, Dictionary<string, JsonElement> Payload);

    private static Plan Build(AudioSpeechRequest request, Dictionary<string, JsonElement> payload, bool streaming, bool language)
    {
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("Respeecher text is required.");
        if (request.Speed is not null || request.Instructions is not null || language)
            throw new ProviderRequestException("Respeecher selects language by model and uses native sampling_params instead of speed or instructions.", 422);
        var format = streaming ? "pcm" : "wav";
        if (request.ResponseFormat is { } selected && !selected.Equals(format, StringComparison.OrdinalIgnoreCase)
            && !(streaming && selected is "raw" or "audio/pcm"))
            throw new ProviderRequestException($"Respeecher requires {format} for this speech operation.", 422);
        var parts = request.Model.Split('/', 2);
        if (parts is not [var model, var voiceId] || string.IsNullOrWhiteSpace(voiceId) || model.Length == 0
            || model.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '-' and not '_'))
            throw new ProviderRequestException("Respeecher models must use model/voice_id.");
        var voice = ReadObject(payload, "voice");
        voice["id"] = JsonSerializer.SerializeToElement(voiceId);
        payload["voice"] = JsonSerializer.SerializeToElement(voice);
        payload["transcript"] = JsonSerializer.SerializeToElement(request.Input);
        var output = ReadObject(payload, "output_format");
        if (streaming)
        {
            output["encoding"] = JsonSerializer.SerializeToElement("pcm_s16le");
            output["sample_rate"] = JsonSerializer.SerializeToElement(SampleRate);
            payload["output_format"] = JsonSerializer.SerializeToElement(output);
        }
        else if (output.ContainsKey("encoding"))
            throw new ProviderRequestException("Respeecher byte synthesis returns WAV and does not accept output_format.encoding.", 422);
        return new($"{model}/tts/{(streaming ? "sse" : "bytes")}", payload);
    }

    private static Dictionary<string, JsonElement> ReadObject(Dictionary<string, JsonElement> body, string name)
    {
        if (!body.TryGetValue(name, out var value) || value.ValueKind == JsonValueKind.Null) return new(StringComparer.Ordinal);
        if (value.ValueKind != JsonValueKind.Object) throw new ProviderRequestException($"Respeecher {name} must be an object.");
        return value.EnumerateObject().ToDictionary(property => property.Name, property => property.Value, StringComparer.Ordinal);
    }

    private async IAsyncEnumerable<StreamingSpeechPart> StreamAsync(string model, Plan plan, IReadOnlyDictionary<string, string> headers,
        bool raw, [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        using var response = await SendAsync(client, plan, headers, ct);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        var started = false;
        // Space's /sse endpoint emits newline-delimited JSON, not SSE frames.
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var document = JsonDocument.Parse(line);
            var body = document.RootElement;
            var type = String(body, "type");
            if (type == "error")
            {
                var status = Property(body, "status_code");
                throw new HttpRequestException("Respeecher reported a speech stream error.", null,
                    status.ValueKind == JsonValueKind.Number && status.TryGetInt32(out var code) && code is >= 400 and <= 599 ? (HttpStatusCode)code : null);
            }
            if (type != "chunk" || String(body, "data") is not { } base64) throw new JsonException("Expected a Respeecher audio chunk.");
            byte[] bytes;
            try { bytes = Convert.FromBase64String(base64); }
            catch (FormatException error) { throw new JsonException("Invalid Respeecher audio chunk.", error); }
            if (bytes.Length == 0) continue;
            if (!started)
            {
                started = true;
                yield return new SpeechStreamStartPart();
                yield return new SpeechResponseMetadataPart { ModelId = model, Timestamp = DateTime.UtcNow, Headers = NativeHttp.SafeResponseMetadataHeaders(response) };
            }
            if (raw) yield return new SpeechRawPart { RawValue = body.Clone() };
            var native = ToObject(body);
            native.Remove("data");
            yield return new SpeechAudioPart { Audio = Convert.ToBase64String(bytes), AudioFormat = new() { Type = "pcm", Rate = SampleRate },
                ProviderMetadata = NativeMediaOptions.Metadata(Id, native) };
        }
        ct.ThrowIfCancellationRequested();
        if (!started) throw new IOException("Respeecher returned no speech audio.");
        yield return new SpeechFinishPart();
    }

    private async Task<HttpResponseMessage> SendAsync(HttpClient client, Plan plan, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, plan.Path) { Content = JsonContent.Create(plan.Payload, options: Json) };
        message.Headers.Add("X-API-Key", RequiredKey(credentials, Id));
        NativeHttp.ApplyHeaders(message, headers);
        return await NativeHttp.SendAsync(client, message, ct);
    }
}
