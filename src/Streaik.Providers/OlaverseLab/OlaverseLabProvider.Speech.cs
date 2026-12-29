using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class OlaverseLabProvider : ISpeechProvider, IStreamingSpeechEventsProvider, IChatAudioRoutingProvider
{
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase)
        { "input", "model", "text", "stream", "response_format", "stream_format" };

    public bool IsSpeechModel(string model) => BareId(model).StartsWith("mist-tts-", StringComparison.OrdinalIgnoreCase);
    public bool IsTranscriptionModel(string model) => false;

    private static Dictionary<string, JsonElement> SpeechBody(AudioSpeechRequest request, bool stream)
    {
        var fields = Read(Id, request.AdditionalProperties, SpeechControls);
        if (fields.ContainsKey("voice_clip") || fields.ContainsKey("voice_consent"))
            throw new ProviderRequestException("Olaverse voice cloning is not supported.", 422);
        if (request.Instructions is not null || request.Speed is not null)
            throw new ProviderRequestException("Olaverse speech does not accept instructions or speed.", 422);
        if (!string.IsNullOrWhiteSpace(request.Voice)) Set(fields, "voice", request.Voice);
        if (string.IsNullOrWhiteSpace(StringOption(fields, "voice")) && string.IsNullOrWhiteSpace(StringOption(fields, "language")))
            throw new ProviderRequestException("Olaverse speech requires a voice or language.");
        var format = request.ResponseFormat ?? StringOption(fields, "format") ?? "mp3";
        Set(fields, "format", format switch
        {
            "mp3" or "audio/mpeg" or "audio/mp3" => "mp3",
            "wav" or "audio/wav" => "wav",
            _ => throw new ProviderRequestException("Olaverse speech supports MP3 or WAV.", 422)
        });
        Set(fields, "text", request.Input);
        Set(fields, "model", request.Model);
        Set(fields, "stream", stream);
        return fields;
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = ApiKey();
        var body = SpeechBody(request, false);
        using var client = CreateClient();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "speech", body, NativeHttp.Bearer(key), headers, Json, ct);
        var (audio, type) = Audio(raw);
        var native = Details(raw, key);
        var usage = Property(native, "usage");
        return new SpeechProviderResponse(new ByteArrayContent(audio) { Headers = { ContentType = new(type) } },
            await SpeechMetadataAsync(native, request.Model, ct))
        {
            Usage = usage.ValueKind == JsonValueKind.Object ? usage : null,
            RequestBody = body, ResponseBody = native, ResponseHeaders = NativeHttp.SafeResponseMetadataHeaders(upstream)
                .Where(h => h.Value is not null).ToDictionary(h => h.Key, h => h.Value!)
        };
    }

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct) => StreamAsync(request, false, headers, ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Text is not { Length: > 0 } || request.Text.Any(p => p is not { Type: "text", Text: not null }))
            throw new ProviderRequestException("Olaverse speech requires ordered text parts.");
        var voices = request.Text.Select(p => p.Voice ?? request.Voice).Distinct().ToArray();
        if (voices.Length != 1 || request.Text.Any(p => p.ProviderOptions?.ContainsKey(Id) == true) || request.OutputFormat?.Rate is not null)
            throw new ProviderRequestException("Olaverse supports one voice and one set of options per script, with native sample rate.", 422);
        var fields = ReadScoped(Id, request.ProviderOptions, SpeechControls);
        if (request.Language is { } language) Set(fields, "language", language);
        return StreamAsync(new AudioSpeechRequest
        {
            Model = request.Model, Input = string.Concat(request.Text.Select(p => p.Text)), Voice = voices[0],
            ResponseFormat = request.OutputFormat?.Type, Speed = request.Speed, Instructions = request.Instructions,
            AdditionalProperties = fields
        }, request.IncludeRawChunks == true, headers, ct);
    }

    private async IAsyncEnumerable<StreamingSpeechPart> StreamAsync(AudioSpeechRequest request, bool includeRaw,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var key = ApiKey();
        using var client = CreateClient();
        using var outbound = new HttpRequestMessage(HttpMethod.Post, "speech") { Content = JsonContent.Create(SpeechBody(request, true), options: Json) };
        NativeHttp.ApplyHeaders(outbound, headers);
        outbound.Headers.Authorization = new("Bearer", key);
        outbound.Headers.Accept.ParseAdd("text/event-stream");
        using var response = await NativeHttp.SendAsync(client, outbound, ct);
        if (response.Content.Headers.ContentType?.MediaType != "text/event-stream") throw new JsonException("Expected Olaverse speech events.");
        yield return new SpeechStreamStartPart();
        var receivedAudio = false;
        await foreach (var raw in NativeHttp.ReadSseAsync<JsonElement>(response, Json, _ => false, ct))
        {
            var native = Details(raw, key);
            if (Property(native, "error").ValueKind == JsonValueKind.Object) throw new IOException("Olaverse speech generation failed.");
            if (includeRaw) yield return new SpeechRawPart { RawValue = SafeResult(raw, key) };
            if (Property(native, "done").ValueKind == JsonValueKind.True)
            {
                if (!receivedAudio) throw new JsonException("Olaverse speech returned no audio.");
                var usage = Property(native, "usage");
                yield return new SpeechFinishPart
                {
                    Usage = usage.ValueKind != JsonValueKind.Object ? null : new()
                    {
                        InputCharacters = Count(usage, "characters"), Raw = usage.Deserialize<Dictionary<string, JsonElement>>()
                    },
                    ProviderMetadata = await SpeechMetadataAsync(native, request.Model, ct)
                };
                yield break;
            }
            var (audio, type) = Audio(raw);
            receivedAudio = true;
            // Each event is an independent sound file, not a fragment of a single base64 string.
            yield return new SpeechAudioPart { Audio = Convert.ToBase64String(audio), AudioFormat = new() { Type = type },
                ProviderMetadata = Metadata(Id, native) };
        }
        throw new IOException("Olaverse speech ended without a final event.");
    }

    private async Task<Dictionary<string, JsonElement>> SpeechMetadataAsync(JsonElement native, string model, CancellationToken ct)
    {
        var cost = await CostAsync(String(native, "model") ?? model, "/v1/speech", Property(native, "usage"), ct);
        return ReportedProviderCost.Attach(Metadata(Id, native), cost)!;
    }

    private static JsonElement Details(JsonElement raw, string key)
        => SafeResult(JsonSerializer.SerializeToElement(raw.EnumerateObject().Where(p => p.Name != "audio")
            .ToDictionary(p => p.Name, p => p.Value)), key);

    private static (byte[] Bytes, string Type) Audio(JsonElement raw)
    {
        if (Property(raw, "audio") is not { ValueKind: JsonValueKind.String } data || !data.TryGetBytesFromBase64(out var bytes) || bytes.Length == 0)
            throw new JsonException("Missing or invalid Olaverse speech audio.");
        return (bytes, String(raw, "format") switch
        {
            "mp3" => "audio/mpeg", "wav" => "audio/wav", _ => throw new JsonException("Unexpected Olaverse speech format.")
        });
    }
}
