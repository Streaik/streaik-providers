using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.EdenAI;

internal sealed partial class EdenAIProvider : ISpeechProvider, IStreamingSpeechEventsProvider, ITranscriptionProvider, INativeAudioTranscriptionProvider
{
    private const int AudioLimit = 25 * 1024 * 1024;
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "input", "stream", "stream_format"
    };
    private readonly CompatibleTranscriptionEndpoints _transcription = new(clients, credentials, Id, "audio/transcriptions",
        includeResponseMetadata: true, batchResponseFormat: null);

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => await SpeakAsync(SpeechBody(request), headers, ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeechEventsAsync(SpeechBody(request), request.Model, false, headers, ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Text is not { Length: > 0 } || request.Text.Any(part => part is not { Type: "text", Text: not null }))
            throw new ProviderRequestException("EdenAI speech requires text parts.");
        var script = string.Concat(request.Text.Select(part => part.Text));
        var common = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, SpeechControls);
        if (request.Language is { } language) NativeMediaOptions.Set(common, "language", language);
        if (request.OutputFormat?.Rate is { } rate)
        {
            if (!double.IsFinite(rate) || rate < 1 || rate > int.MaxValue || rate != Math.Truncate(rate))
                throw new ProviderRequestException("EdenAI sample rate must be a positive integer.");
            NativeMediaOptions.Set(common, "sample_rate", (int)rate);
        }

        Dictionary<string, JsonElement>? body = null;
        foreach (var part in request.Text)
        {
            var options = new Dictionary<string, JsonElement>(common, StringComparer.Ordinal);
            foreach (var (name, value) in NativeMediaOptions.ReadScoped(Id, part.ProviderOptions, SpeechControls))
                options[name] = value;
            var next = SpeechBody(new AudioSpeechRequest
            {
                Model = request.Model, Input = script, Voice = part.Voice ?? request.Voice,
                ResponseFormat = request.OutputFormat?.Type, Instructions = request.Instructions, Speed = request.Speed,
                AdditionalProperties = options
            });
            if (body is not null && !JsonNode.DeepEquals(ToObject(body), ToObject(next)))
                throw new ProviderRequestException("EdenAI speech requires a single effective voice and configuration per script.", 422);
            body = next;
        }
        return SpeechEventsAsync(body!, request.Model, request.IncludeRawChunks == true, headers, ct);
    }

    private static Dictionary<string, JsonElement> SpeechBody(AudioSpeechRequest request)
    {
        var payload = NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechControls);
        NativeMediaOptions.Set(payload, "model", request.Model);
        NativeMediaOptions.Set(payload, "input", RequireText(request.Input, "speech input"));
        var voice = request.Voice ?? StringValue(payload.GetValueOrDefault("voice"));
        NativeMediaOptions.Set(payload, "voice", RequireText(voice, "a voice"));
        if (request.ResponseFormat is { } format) NativeMediaOptions.Set(payload, "response_format", format);
        if (request.Instructions is { } instructions) NativeMediaOptions.Set(payload, "instructions", instructions);
        if (request.Speed is { } speed) NativeMediaOptions.Set(payload, "speed", speed);
        return payload;
    }

    private async Task<SpeechProviderResponse> SpeakAsync(Dictionary<string, JsonElement> body, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = ApiKey();
        using var client = CreateClient();
        using var upstream = await SendAsync(client, HttpMethod.Post, "audio/speech", JsonContent.Create(body, options: Json), "Bearer", key, headers, ct);
        var mime = upstream.Content.Headers.ContentType?.MediaType;
        if (mime is null or "application/octet-stream") mime = StringValue(body.GetValueOrDefault("response_format")) switch
        {
            "opus" => "audio/ogg", "aac" => "audio/aac", "flac" => "audio/flac", "wav" => "audio/wav", "pcm" => "audio/pcm", _ => "audio/mpeg"
        };
        if (!mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)) throw new JsonException("EdenAI returned a non-audio response.");
        await upstream.Content.LoadIntoBufferAsync(AudioLimit, ct);
        var bytes = await upstream.Content.ReadAsByteArrayAsync(ct);
        if (bytes.Length == 0) throw new JsonException("EdenAI returned empty audio.");

        var rawHeaders = NativeHttp.SafeResponseMetadataHeaders(upstream);
        var provider = ReadEdenHeader("x-edenai-provider");
        var cost = ReadEdenHeader("x-edenai-cost");
        var native = NativeMediaOptions.SafeResult(JsonSerializer.SerializeToElement(new { provider, cost, headers = rawHeaders }), key);
        var metadata = Metadata(native, ReportedProviderCost.Amount(JsonSerializer.SerializeToElement(cost)));
        return new SpeechProviderResponse(new ByteArrayContent(bytes) { Headers = { ContentType = new MediaTypeHeaderValue(mime) } }, metadata);

        string? ReadEdenHeader(string name) => upstream.Headers.TryGetValues(name, out var values)
            || upstream.Content.Headers.TryGetValues(name, out values) ? rawHeaders[name] = string.Join(", ", values) : null;
    }

    private async IAsyncEnumerable<StreamingSpeechPart> SpeechEventsAsync(Dictionary<string, JsonElement> body, string model, bool includeRaw,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        using var response = await SpeakAsync(body, headers, ct);
        var metadata = response.ProviderMetadata;
        var native = metadata![Id];
        yield return new SpeechStreamStartPart();
        yield return new SpeechResponseMetadataPart { ModelId = model, Timestamp = DateTime.UtcNow, Headers = Property(native, "headers").Deserialize<Dictionary<string, string>>() };
        if (includeRaw) yield return new SpeechRawPart { RawValue = native };
        yield return new SpeechAudioPart
        {
            Audio = Convert.ToBase64String(await response.Content.ReadAsByteArrayAsync(ct)),
            AudioFormat = new() { Type = response.Content.Headers.ContentType!.MediaType! }
        };
        yield return new SpeechFinishPart { ProviderMetadata = metadata };
    }

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _transcription.NativeAsync(model, request, headers, ct, emulateStreaming: true);

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var result = await _transcription.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);
        var raw = result.ProviderMetadata![Id];
        var native = NativeMediaOptions.SafeResult(raw, ApiKey());
        result.Response.Body = native;
        result.ProviderMetadata = Metadata(native, ReportedProviderCost.Amount(Property(raw, "cost")));
        return result;
    }

    private static string? StringValue(JsonElement element) => element.ValueKind == JsonValueKind.String ? element.GetString() : null;
}
