using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class SunbirdAIProvider
{
    private const int AudioLimit = 32 * 1024 * 1024;
    private static readonly HashSet<string> SpeechFields = new(StringComparer.OrdinalIgnoreCase)
        { "input", "text", "model", "stream_format" };

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var audio = await SynthesizeAsync(request, headers, ct);
        var content = new ByteArrayContent(Convert.FromBase64String(audio.Data));
        content.Headers.ContentType = new(audio.Mime);
        return new SpeechProviderResponse(content, NativeMediaOptions.Metadata(Id, audio.Metadata));
    }

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeechEventsAsync(request, null, false, headers, ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Text is not { Length: > 0 } || request.Text.Any(part => part is not { Type: "text", Text: not null }))
            throw new ProviderRequestException("SunbirdAI speech requires text parts.");
        var first = request.Text[0];
        var voice = first.Voice ?? request.Voice;
        var options = Options(first.ProviderOptions);
        if (request.Text.Any(part => (part.Voice ?? request.Voice) != voice ||
            !JsonNode.DeepEquals(JsonSerializer.SerializeToNode(options, Json), JsonSerializer.SerializeToNode(Options(part.ProviderOptions), Json))))
            throw new ProviderRequestException("SunbirdAI requires one voice and configuration per speech request.", 422);
        if (request.OutputFormat?.Rate is { } rate)
        {
            if (rate <= 0 || rate > int.MaxValue || rate != Math.Truncate(rate))
                throw new ProviderRequestException("SunbirdAI sample rate must be a positive integer.");
            NativeMediaOptions.Set(options, "sample_rate", (int)rate);
        }
        if (request.Language is { } language) NativeMediaOptions.Set(options, "language", language);
        return SpeechEventsAsync(new() { Model = request.Model, Input = string.Concat(request.Text.Select(part => part.Text)),
            Voice = voice, Instructions = request.Instructions, Speed = request.Speed, ResponseFormat = request.OutputFormat?.Type,
            AdditionalProperties = options }, request.OutputFormat?.Rate, request.IncludeRawChunks == true, headers, ct);

        Dictionary<string, JsonElement> Options(Dictionary<string, JsonElement>? part)
        {
            var result = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, SpeechFields);
            foreach (var (name, value) in NativeMediaOptions.ReadScoped(Id, part, SpeechFields)) NativeMediaOptions.Set(result, name, value);
            return result;
        }
    }

    private async IAsyncEnumerable<StreamingSpeechPart> SpeechEventsAsync(AudioSpeechRequest request, double? rate, bool includeRaw,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var audio = await SynthesizeAsync(request, headers, ct);
        yield return new SpeechStreamStartPart();
        yield return new SpeechResponseMetadataPart { ModelId = request.Model, Timestamp = DateTime.UtcNow, Headers = audio.Headers };
        if (includeRaw) yield return new SpeechRawPart { RawValue = audio.Metadata };
        yield return new SpeechAudioPart { Audio = audio.Data, AudioFormat = new() { Type = audio.Mime, Rate = rate } };
        yield return new SpeechFinishPart { ProviderMetadata = NativeMediaOptions.Metadata(Id, audio.Metadata) };
    }

    private async Task<SpeechResult> SynthesizeAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("SunbirdAI speech requires text.");
        var fields = NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechFields);
        NativeMediaOptions.Set(fields, "model", request.Model);
        NativeMediaOptions.Set(fields, "text", request.Input);
        if (request.Voice is { } voice) NativeMediaOptions.Set(fields, "voice", voice);
        if (request.ResponseFormat is { } format) NativeMediaOptions.Set(fields, "response_format", format);
        if (request.Speed is { } speed) NativeMediaOptions.Set(fields, "speed", speed);
        if (request.Instructions is { } instructions) NativeMediaOptions.Set(fields, "instructions", instructions);

        using var client = CreateClient();
        var key = ApiKey();
        using var upstream = await SendAsync(client, HttpMethod.Post, "audio/speech", JsonContent.Create(fields, options: Json), "Bearer", key, headers, ct);
        var responseHeaders = NativeHttp.SafeResponseMetadataHeaders(upstream);
        var mime = upstream.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
        var fallback = fields.TryGetValue("response_format", out var requested) && requested.ValueKind == JsonValueKind.String
            ? AudioMime(requested.GetString()) : AudioMime(null);
        if (mime is "application/json" || mime?.EndsWith("+json", StringComparison.Ordinal) == true)
        {
            var body = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
            var url = String(body, "audio_url") ?? throw new JsonException("SunbirdAI did not return an audio URL.");
            using var delivery = CreateClient(Assets);
            var (data, mediaType) = await PublicMediaDelivery.DownloadAsync(delivery, url, fallback, AudioLimit, ct);
            return new(data, mediaType, NativeMediaOptions.SafeResult(body, key, url), responseHeaders);
        }
        if (mime is null or "application/octet-stream") mime = fallback;
        if (!mime.StartsWith("audio/", StringComparison.Ordinal)) throw new JsonException("SunbirdAI did not return audio.");
        if (upstream.Content.Headers.ContentLength > AudioLimit) throw new ProviderRequestException("SunbirdAI audio is too large.", 413);
        await using var stream = await upstream.Content.ReadAsStreamAsync(ct);
        var encoded = await BoundedBase64Async(stream, AudioLimit, ct);
        return new(encoded, mime, JsonSerializer.SerializeToElement(new { statusCode = (int)upstream.StatusCode,
            contentType = mime, contentLength = upstream.Content.Headers.ContentLength }, Json), responseHeaders);
    }

    private static string AudioMime(string? format) => format?.ToLowerInvariant() switch
    {
        "wav" => "audio/wav", "opus" => "audio/opus", "ogg" => "audio/ogg", "flac" => "audio/flac",
        "aac" => "audio/aac", "pcm" => "audio/pcm", _ => "audio/mpeg"
    };

    private sealed record SpeechResult(string Data, string Mime, JsonElement Metadata, Dictionary<string, string> Headers);
}
