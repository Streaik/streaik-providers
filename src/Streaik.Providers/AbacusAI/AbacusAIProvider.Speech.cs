using System.Globalization;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.AbacusAI;

internal sealed partial class AbacusAIProvider : ISpeechProvider, IStreamingSpeechEventsProvider
{
    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var plan = SpeechPayload(request.Model, request.Input, request.Voice, request.ResponseFormat, request.Instructions,
            request.Speed, SpeechOptions(request.AdditionalProperties));
        var (raw, upstream) = await SendMediaAsync(plan.Body, headers, ct);
        var audio = Property(MediaMessage(raw), "audio");
        var data = String(audio, "data") ?? throw new JsonException("AbacusAI speech response did not contain audio.");
        var format = String(audio, "format") is { } reported ? UpstreamAudioFormat(reported) : plan.Format;
        var content = new ByteArrayContent(Decode(data)) { Headers = { ContentType = new(AudioMime(format)) } };
        return new SpeechProviderResponse(content, MediaMetadata(raw, upstream, warnings: plan.Warnings));
    }

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => StreamSpeechCoreAsync(SpeechPayload(request.Model, request.Input, request.Voice, request.ResponseFormat, request.Instructions,
            request.Speed, SpeechOptions(request.AdditionalProperties)), includeRaw: false, headers, ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Text is not { Length: > 0 } || request.Text.Any(part => part is null || part.Type != "text" || part.Text is null))
            throw new ProviderRequestException("AbacusAI speech requires ordered text parts.");
        var voices = request.Text.Select(part => part.Voice ?? request.Voice ?? "alloy").Distinct(StringComparer.Ordinal).ToArray();
        if (voices.Length != 1) throw new ProviderRequestException("AbacusAI speech accepts one voice per request.", 422);
        var options = SpeechOptions(request.ProviderOptions);
        JsonObject? partOptions = null;
        foreach (var part in request.Text)
        {
            var current = SpeechOptions(part.ProviderOptions);
            if (partOptions is not null && !JsonNode.DeepEquals(partOptions, current))
                throw new ProviderRequestException("AbacusAI speech requires identical options for all text parts.", 422);
            partOptions ??= current;
        }
        Merge(options, partOptions!);
        if (request.Language is { } language) options["language"] = language;
        var plan = SpeechPayload(request.Model, string.Concat(request.Text.Select(part => part.Text)), voices[0], request.OutputFormat?.Type,
            request.Instructions, request.Speed, options);
        if (request.OutputFormat?.Rate is not null) plan.Warnings.Add(new { type = "unsupported", feature = "outputFormat.rate" });
        return StreamSpeechCoreAsync(plan, request.IncludeRawChunks == true, headers, ct);
    }

    private static JsonObject SpeechOptions(IReadOnlyDictionary<string, JsonElement>? options)
        => MediaOptions(options, "response_format", "stream_format", "voice", "speed", "instructions");

    private sealed record SpeechPlan(JsonObject Body, string Format, List<object> Warnings);

    private static SpeechPlan SpeechPayload(string model, string input, string? voice, string? format, string? instructions, double? speed, JsonObject options)
    {
        if (string.IsNullOrWhiteSpace(input)) throw new ProviderRequestException("AbacusAI speech requires text.");
        var prompt = "Read the following text aloud exactly as written, without adding commentary.";
        if (!string.IsNullOrWhiteSpace(instructions)) prompt += $"\nDelivery instructions: {instructions}";
        if (TextOption(options, "language") is { Length: > 0 } language) prompt += $"\nSpeak in {language}.";
        options.Remove("language");
        var warnings = new List<object>();
        if (speed is { } rate)
        {
            if (!double.IsFinite(rate) || rate <= 0) throw new ProviderRequestException("Speech speed must be positive.");
            prompt += $"\nSpeak at {rate.ToString(CultureInfo.InvariantCulture)} times normal speed.";
            warnings.Add(new { type = "other", message = "Speech speed is a model instruction, not a guaranteed playback rate." });
        }
        var payload = MediaPayload(model, new[] { new { role = "system", content = prompt }, new { role = "user", content = input } });
        payload["audio"] = new JsonObject { ["voice"] = voice ?? "alloy", ["format"] = AudioFormatName(format ?? "mp3") };
        if (options["audio"] is not (null or JsonObject)) throw new ProviderRequestException("AbacusAI audio options must be an object.");
        Merge(payload, options);
        var audio = payload["audio"] as JsonObject ?? throw new ProviderRequestException("AbacusAI requires audio options.");
        var selected = AudioFormatName(TextOption(audio, "format") ?? "mp3");
        audio["format"] = selected;
        payload["modalities"] = new JsonArray("text", "audio");
        return new(payload, selected, warnings);
    }

    private async IAsyncEnumerable<StreamingSpeechPart> StreamSpeechCoreAsync(SpeechPlan plan, bool includeRaw,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var payload = plan.Body;
        payload["stream"] = true;
        if (payload["stream_options"] is not JsonObject options) payload["stream_options"] = options = new();
        options["include_usage"] = true;
        using var client = CreateClient();
        using var outbound = new HttpRequestMessage(HttpMethod.Post, MediaPath) { Content = JsonContent.Create(payload, options: Json) };
        outbound.Headers.Authorization = new("Bearer", ApiKey());
        outbound.Headers.Accept.ParseAdd("text/event-stream");
        NativeHttp.ApplyHeaders(outbound, headers);
        using var response = await NativeHttp.SendAsync(client, outbound, ct);
        if (response.Content.Headers.ContentType?.MediaType != "text/event-stream") throw new JsonException("Expected AbacusAI speech SSE.");
        var upstream = NativeHttp.SafeResponseMetadataHeaders(response);
        yield return new SpeechStreamStartPart { Warnings = plan.Warnings };
        var format = plan.Format;
        var pending = "";
        var finished = false;
        var metadataSent = false;
        long bytesSent = 0;
        var providerFields = new JsonObject();
        JsonElement usage = default;
        await foreach (var raw in NativeHttp.ReadSseAsync<JsonElement>(response, Json, _ => false, ct))
        {
            CheckMediaError(raw);
            var safe = SafeMediaBody(raw);
            var safeObject = Copy(safe)!.AsObject();
            safeObject.Remove("choices");
            foreach (var (name, value) in safeObject)
                if (value is not null) providerFields[name] = value.DeepClone();
            if (Property(raw, "usage") is { ValueKind: JsonValueKind.Object } metrics) usage = metrics;
            if (!metadataSent)
            {
                metadataSent = true;
                yield return new SpeechResponseMetadataPart { Timestamp = Timestamp(raw), ModelId = String(raw, "model"),
                    Headers = upstream, Body = safe };
            }
            if (includeRaw) yield return new SpeechRawPart { RawValue = SafeMediaBody(raw, includeOutputAudio: true) };
            var choice = Array(Property(raw, "choices")).FirstOrDefault();
            if (String(choice, "finish_reason") is { } reason)
            {
                if (reason != "stop") throw new JsonException("AbacusAI did not complete speech generation.");
                finished = true;
            }
            var delta = Property(choice, "delta");
            if (String(delta, "refusal") is { Length: > 0 }) throw new JsonException("AbacusAI refused speech generation.");
            var audio = Property(delta, "audio");
            if (String(audio, "format") is { } reported)
            {
                var next = UpstreamAudioFormat(reported);
                if ((bytesSent > 0 || pending.Length > 0) && next != format) throw new JsonException("AbacusAI changed the streamed audio format.");
                format = next;
            }
            if (String(audio, "data") is not { Length: > 0 } data) continue;
            pending += string.Concat(data.Where(character => !char.IsWhiteSpace(character)));
            var length = pending.Length - pending.Length % 4;
            if (length != 0)
            {
                yield return AudioChunk(pending[..length]);
                pending = pending[length..];
            }
        }
        if (!finished) throw new IOException("AbacusAI speech ended without a stop event.");
        if (pending.Length != 0) yield return AudioChunk(pending.PadRight(4, '='));
        if (bytesSent == 0) throw new JsonException("AbacusAI speech returned no audio.");
        yield return new SpeechFinishPart { Usage = usage.ValueKind != JsonValueKind.Object ? null : new() {
            InputTokens = Integer(usage, "prompt_tokens"), OutputTokens = Integer(usage, "completion_tokens"),
            Raw = usage.EnumerateObject().ToDictionary(field => field.Name, field => field.Value) },
            ProviderMetadata = MediaMetadata(JsonSerializer.SerializeToElement(providerFields, Json), upstream) };

        SpeechAudioPart AudioChunk(string encoded)
        {
            var bytes = Decode(encoded);
            bytesSent += bytes.Length;
            if (bytesSent > MediaLimit) throw new JsonException("AbacusAI returned oversized audio.");
            return new() { Audio = Convert.ToBase64String(bytes), AudioFormat = new() { Type = AudioMime(format) } };
        }
    }

    private static string UpstreamAudioFormat(string format)
    {
        try { return AudioFormatName(format); }
        catch (ProviderRequestException error) { throw new JsonException("AbacusAI returned an unsupported audio format.", error); }
    }

    private static string AudioFormatName(string format, bool input = false)
    {
        var name = format.Split(';', 2)[0].Trim().ToLowerInvariant() switch
        {
            "mpeg" or "audio/mpeg" or "audio/mp3" => "mp3", "audio/wav" or "audio/x-wav" or "audio/wave" or "wave" => "wav",
            "audio/mp4" or "audio/x-m4a" or "audio/m4a" or "mp4" => "m4a", "audio/x-flac" => "flac",
            var other when other.StartsWith("audio/", StringComparison.Ordinal) => other[6..], var other => other
        };
        if (input ? name is not ("wav" or "mp3" or "ogg" or "flac" or "webm" or "m4a" or "aac" or "pcm" or "mpga")
            : name is not ("mp3" or "wav" or "opus" or "aac" or "flac"))
            throw new ProviderRequestException("Unsupported AbacusAI audio format.", 415);
        return name;
    }

    private static string AudioMime(string format) => format == "mp3" ? "audio/mpeg" : $"audio/{format}";
}
