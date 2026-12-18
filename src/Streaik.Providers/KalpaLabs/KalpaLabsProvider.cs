using System.Buffers.Text;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.KalpaLabs;

public static class KalpaLabsRegistration
{
    public static IServiceCollection AddKalpaLabs(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, KalpaLabsProvider.Id, "https://api.kalpalabs.ai/v1/");
        return services.AddProvider<KalpaLabsProvider>(KalpaLabsProvider.Id);
    }
}

internal sealed partial class KalpaLabsProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, ISpeechProvider, IStreamingSpeechEventsProvider
{
    internal const string Id = "kalpalabs";
    private const int DefaultRate = 24000, MaxAudioBytes = 32 * 1024 * 1024;
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase)
        { "input", "model", "text", "messages", "stream", "stream_format", "response_format", "output_format", "speed", "instructions", "language",
          "tools", "tool_choice", "mcp_servers", "store", "background" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { Length: > 0 } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var models = await NativeHttp.GetAsync<JsonElement>(client, "models", NativeHttp.Bearer(key), ct);
        var voices = await NativeHttp.GetAsync<JsonElement>(client, "voices", NativeHttp.Bearer(key), ct);
        foreach (var model in Array(Property(models, "data")))
        {
            ct.ThrowIfCancellationRequested();
            if (String(model, "id") is not { Length: > 0 } id || Property(model, "deprecated").ValueKind == JsonValueKind.True) continue;
            var modes = Strings(model, "modes");
            if (!modes.Contains("tts") && !modes.Contains("converse")) continue;
            var tags = modes.Concat(Strings(model, "languages")).Concat(Strings(model, "speakers").Select(s => "speaker:" + s)).ToList();
            if (Property(model, "default").ValueKind == JsonValueKind.True) tags.Add("default");
            var name = String(model, "display_name") ?? id;
            var description = String(model, "description");
            yield return new() { Id = id, Name = name, Description = description, OwnedBy = "KalpaLabs", Type = "speech", Tags = tags };
            if (!modes.Contains("tts")) continue;
            foreach (var voice in Array(Property(voices, "data")))
            {
                if (String(voice, "id") is not { Length: > 0 } voiceId || !Strings(voice, "models").Contains(id)) continue;
                yield return new() { Id = $"{id}/{voiceId}", Name = $"{name} / {String(voice, "name") ?? voiceId}", Description = description,
                    OwnedBy = "KalpaLabs", Type = "speech", Tags = [.. tags, "voice", .. StringsOrEmpty(String(voice, "gender"))] };
            }
        }
    }

    private static IEnumerable<string> Strings(JsonElement data, string name)
        => Array(Property(data, name)).Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!);
    private static IEnumerable<string> StringsOrEmpty(string? value) => value is null ? [] : [value];

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var pcm = Format(request.ResponseFormat, streaming: false);
        var plan = PlanSpeech(request, pcm);
        if (!pcm)
        {
            var (body, _) = await ReadBufferedAsync(plan, headers, ct);
            return AudioResponse(Decode(Wav(body) ?? throw new JsonException("KalpaLabs returned no speech audio."), pcm: false), "audio/wav", body);
        }
        using var buffer = new MemoryStream();
        JsonElement end = default;
        await foreach (var frame in ReadStreamAsync(plan, headers, ct))
        {
            if (frame.Audio is { } audio)
            {
                var bytes = Decode(audio, pcm: true);
                if (buffer.Length + bytes.Length > MaxAudioBytes) throw new IOException("KalpaLabs audio exceeds the inline size limit.");
                buffer.Write(bytes);
            }
            if (frame.Kind == "end") end = frame.Body;
        }
        if (buffer.Length == 0) throw new JsonException("KalpaLabs returned no speech audio.");
        return AudioResponse(buffer.ToArray(), "audio/pcm", end);
    }

    private static SpeechProviderResponse AudioResponse(byte[] data, string type, JsonElement body)
        => new(new ByteArrayContent(data) { Headers = { ContentType = new MediaTypeHeaderValue(type) } }, NativeMediaOptions.Metadata(Id, body));

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeechParts(PlanSpeech(request, streaming: true), false, headers, ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var parts = request.Text;
        if (parts is null || parts.Length == 0 || parts.Any(part => part is null || part.Type != "text" || part.Text is null))
            throw new ProviderRequestException("KalpaLabs requires text parts.");
        var text = string.Concat(parts.Select(part => part.Text));
        var global = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, Controls);
        var rate = request.OutputFormat?.Rate;
        if (rate is { } sampleRate && (!(sampleRate >= 1 && sampleRate <= int.MaxValue) || sampleRate % 1 != 0))
            throw new ProviderRequestException("Invalid KalpaLabs output sample rate.");
        SpeechPlan? plan = null;
        foreach (var part in parts)
        {
            var options = new Dictionary<string, JsonElement>(global, StringComparer.OrdinalIgnoreCase);
            foreach (var (name, value) in NativeMediaOptions.ReadScoped(Id, part.ProviderOptions, Controls)) options[name] = value;
            var current = PlanSpeech(new() { Model = request.Model, Input = text, Voice = part.Voice ?? request.Voice,
                ResponseFormat = request.OutputFormat?.Type, Speed = request.Speed, Instructions = request.Instructions,
                AdditionalProperties = new() { [Id] = JsonSerializer.SerializeToElement(options, Json) } }, true, (int?)rate);
            if (plan is not null && (plan.Path != current.Path || !JsonNode.DeepEquals(plan.Payload, current.Payload)))
                throw new ProviderRequestException("KalpaLabs requires one effective voice and configuration per script.", 422);
            plan ??= current;
        }
        if (request.Language is not null) Warn(plan!, "language");
        return SpeechParts(plan!, request.IncludeRawChunks == true, headers, ct);
    }

    private async IAsyncEnumerable<StreamingSpeechPart> SpeechParts(SpeechPlan plan, bool raw, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var frame in ReadStreamAsync(plan, headers, ct))
        {
            if (frame.Kind == "meta") yield return new SpeechStreamStartPart { Warnings = plan.Warnings };
            if (raw) yield return new SpeechRawPart { RawValue = new { @event = frame.Kind, data = frame.Body } };
            if (frame.Kind == "meta") yield return new SpeechResponseMetadataPart
                { Timestamp = DateTime.UtcNow, ModelId = $"{Id}/{plan.Model}", Body = frame.Body, Headers = frame.Headers };
            if (frame.Audio is { } audio) yield return new SpeechAudioPart
                { Audio = audio, AudioFormat = new() { Type = "audio/pcm", Rate = frame.Rate } };
            if (frame.Kind == "end")
            {
                var usage = Property(frame.Body, "usage");
                yield return new SpeechFinishPart { ProviderMetadata = NativeMediaOptions.Metadata(Id, frame.Body),
                    Usage = usage.ValueKind == JsonValueKind.Object ? new() { InputCharacters = Property(usage, "input_chars").GetInt64(),
                        Raw = usage.EnumerateObject().ToDictionary(p => p.Name, p => p.Value) } : null };
            }
        }
    }

    private sealed record SpeechPlan(string Model, string Path, JsonObject Payload, int Rate, bool NamedVoice)
    {
        internal List<object> Warnings { get; } = [];
    }

    private static SpeechPlan PlanSpeech(AudioSpeechRequest request, bool streaming, int? outputRate = null)
    {
        if (streaming && !Format(request.ResponseFormat, true)) throw new ProviderRequestException("KalpaLabs streaming returns PCM only.", 422);
        var options = ReadOptions(request.AdditionalProperties);
        var plan = MakePlan(request.Model, request.Input, request.Voice, options, streaming, outputRate);
        if (request.Speed is not null) Warn(plan, "speed");
        if (request.Instructions is not null) Warn(plan, "instructions");
        if (request.AdditionalProperties?.ContainsKey("language") == true) Warn(plan, "language");
        return plan;
    }

    private static void Warn(SpeechPlan plan, string feature) => plan.Warnings.Add(new { type = "ignored", feature });
    private static Dictionary<string, JsonElement> ReadOptions(IReadOnlyDictionary<string, JsonElement>? options)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in NativeMediaOptions.Read(Id, options, Controls)) result[name] = value;
        return result;
    }

    private static SpeechPlan MakePlan(string model, string? text, string? explicitVoice, Dictionary<string, JsonElement> options,
        bool streaming, int? outputRate = null)
    {
        var (native, modelVoice) = ModelParts(model);
        var nativeVoice = PullString(options, "voice");
        var speaker = PullString(options, "speaker");
        var voice = modelVoice ?? explicitVoice ?? nativeVoice;
        var configuredRate = options.Remove("sample_rate", out var rateValue) ? ReadRate(rateValue, request: true) : (int?)null;
        var rate = outputRate ?? configuredRate ?? DefaultRate;
        if (rate is not (8000 or 16000 or 22050 or 24000 or 32000 or 44100 or 48000))
            throw new ProviderRequestException("Unsupported KalpaLabs sample rate.");
        var conversation = options.Remove("conversation", out var turns) ? Conversation(turns) : null;
        if (options.Remove("params", out var parameters)) ValidateParams(parameters);
        var payload = JsonSerializer.SerializeToNode(options, Json)!.AsObject();
        if (parameters.ValueKind != JsonValueKind.Undefined) payload["params"] = JsonNode.Parse(parameters.GetRawText());
        payload["model"] = native;
        string path;
        if (voice is not null)
        {
            if (string.IsNullOrWhiteSpace(voice) || voice is "." or ".." || voice.Any(ch => char.IsControl(ch) || ch is '/' or '\\'))
                throw new ProviderRequestException("Invalid KalpaLabs voice ID.");
            if (conversation is not null || speaker is not null) throw new ProviderRequestException("KalpaLabs named voices cannot be combined with conversation or speaker options.");
            ValidateText(text, required: true);
            payload["text"] = text;
            payload["sample_rate"] = rate;
            payload["output_format"] = streaming ? "pcm_s16le" : "wav";
            path = "tts/" + Uri.EscapeDataString(voice);
        }
        else
        {
            if (rate != DefaultRate) throw new ProviderRequestException("KalpaLabs converse does not support resampling.", 422);
            if (conversation is null)
            {
                ValidateText(text, required: true);
                conversation = new JsonArray(Turn(speaker ?? "0", text));
            }
            payload["conversation"] = conversation;
            path = "converse";
        }
        var plan = new SpeechPlan(native, path + (streaming ? "/stream" : ""), payload, rate, voice is not null);
        if (modelVoice is not null && (explicitVoice is not null && explicitVoice != modelVoice || nativeVoice is not null && nativeVoice != modelVoice)) Warn(plan, "voice");
        if (outputRate is not null && configuredRate is not null && outputRate != configuredRate) Warn(plan, "sample_rate");
        return plan;
    }

    private static (string Model, string? Voice) ModelParts(string value)
    {
        var parts = value.Split('/');
        if (parts.Length > 2 || parts.Any(string.IsNullOrWhiteSpace)) throw new ProviderRequestException("Use a KalpaLabs model or model/voice ID.");
        return (parts[0], parts.Length == 1 ? null : parts[1]);
    }

    private static string? PullString(Dictionary<string, JsonElement> options, string name)
        => !options.Remove(name, out var value) || value.ValueKind == JsonValueKind.Null ? null
            : value.ValueKind == JsonValueKind.String ? value.GetString() : throw new ProviderRequestException($"KalpaLabs {name} must be a string.");

    private static JsonArray Conversation(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() is < 1 or > 64)
            throw new ProviderRequestException("KalpaLabs requires 1 to 64 conversation turns.");
        var turns = new JsonArray();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("Invalid KalpaLabs conversation turn.");
            var turn = JsonNode.Parse(item.GetRawText())!.AsObject();
            if (!item.TryGetProperty("speaker", out var speaker)) turn["speaker"] = "0";
            else if (speaker.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(speaker.GetString()))
                throw new ProviderRequestException("KalpaLabs requires a speaker for each turn.");
            foreach (var field in new[] { "text", "audio_wav_b64" })
            {
                var part = Property(item, field);
                if (part.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) continue;
                if (part.ValueKind != JsonValueKind.String) throw new ProviderRequestException($"Invalid KalpaLabs turn {field}.");
                if (field == "text") ValidateText(part.GetString(), false);
                else ValidateAudio(part.GetString(), pcm: false, request: true);
            }
            turns.Add(turn);
        }
        return turns;
    }

    private static JsonObject Turn(string speaker, string? text = null, string? wav = null)
    {
        var result = new JsonObject { ["speaker"] = speaker };
        if (text is not null) result["text"] = text;
        if (wav is not null) result["audio_wav_b64"] = wav;
        return result;
    }

    private static void ValidateParams(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("KalpaLabs params must be an object.");
        foreach (var property in value.EnumerateObject())
        {
            if (property.Name is "temperature" or "acoustic_temperature" && (property.Value.ValueKind != JsonValueKind.Number
                || !property.Value.TryGetDouble(out var number) || !double.IsFinite(number) || number is < 0 or > 1.5))
                throw new ProviderRequestException("KalpaLabs temperatures must be between 0 and 1.5.");
            if (property.Name == "audio_quality" && (property.Value.ValueKind != JsonValueKind.String || property.Value.GetString() is not ("low" or "medium" or "high")))
                throw new ProviderRequestException("Invalid KalpaLabs audio_quality.");
        }
    }

    private static void ValidateText(string? text, bool required)
    {
        if (required && string.IsNullOrWhiteSpace(text) || text is not null && text.EnumerateRunes().Count() > 8000)
            throw new ProviderRequestException("KalpaLabs requires nonempty synthesis text and limits each turn to 8,000 characters.");
    }

    private static bool Format(string? value, bool streaming) => value?.ToLowerInvariant() switch
    {
        null => streaming, "wav" or "audio/wav" or "audio/x-wav" => false, "pcm" or "pcm_s16le" or "pcm16" or "audio/pcm" => true,
        _ => throw new ProviderRequestException("KalpaLabs supports WAV and PCM only.", 422)
    };

    private static int ReadRate(JsonElement value, bool request = false)
        => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var rate) && rate is > 0 and <= 384000 ? rate
            : throw (request ? new ProviderRequestException("Invalid KalpaLabs sample rate.") : new JsonException("Invalid KalpaLabs sample rate."));

    private static string? Wav(JsonElement body)
    {
        var reply = Property(body, "reply");
        var audio = Property(reply.ValueKind == JsonValueKind.Object ? reply : body, "audio");
        if (audio.ValueKind == JsonValueKind.Null) return null;
        if (String(audio, "format") != "wav") throw new JsonException("KalpaLabs returned unexpected audio encoding.");
        var data = String(audio, "data_b64");
        ValidateAudio(data, pcm: false);
        return data;
    }

    private static byte[] Decode(string audio, bool pcm)
    {
        ValidateAudio(audio, pcm);
        return Convert.FromBase64String(audio);
    }

    private static int ValidateAudio(string? audio, bool pcm, bool request = false)
        => audio is not null && audio.Length <= (MaxAudioBytes + 2L) / 3 * 4 && Base64.IsValid(audio.AsSpan(), out var bytes)
            && bytes is > 0 and <= MaxAudioBytes && (!pcm || bytes % 2 == 0) ? bytes
            : throw (request ? new ProviderRequestException("KalpaLabs requires valid inline base64 WAV audio.") : new JsonException("KalpaLabs returned invalid audio."));

    private async Task<(JsonElement Body, Dictionary<string, string?> Headers)> ReadBufferedAsync(SpeechPlan plan,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        var key = RequiredKey(credentials, Id);
        var (body, responseHeaders) = await NativeHttp.PostJsonAsync(client, plan.Path, plan.Payload, NativeHttp.Bearer(key), headers, Json, ct);
        return (NativeMediaOptions.SafeResult(body, key), NativeHttp.SafeResponseMetadataHeaders(responseHeaders));
    }

    private sealed record Frame(string Kind, JsonElement Body, int Rate, string? Audio = null, Dictionary<string, string>? Headers = null);

    private async IAsyncEnumerable<Frame> ReadStreamAsync(SpeechPlan plan, IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        var key = RequiredKey(credentials, Id);
        var expected = plan.NamedVoice ? "audio/pcm" : "text/event-stream";
        using var message = NativeHttp.Post(plan.Path, plan.Payload, NativeHttp.Bearer(key), headers, Json, expected);
        using var response = await NativeHttp.SendAsync(client, message, ct);
        if (response.Content.Headers.ContentType?.MediaType != expected) throw new IOException("KalpaLabs returned an unexpected speech stream format.");
        var upstream = NativeHttp.SafeResponseMetadataHeaders(response)
            .Where(header => !header.Value.Contains(key, StringComparison.Ordinal))
            .ToDictionary(header => header.Key, header => header.Value, StringComparer.OrdinalIgnoreCase);
        if (!plan.NamedVoice)
        {
            int? rate = null;
            await foreach (var (kind, json) in NativeHttp.ReadNamedSseAsync(response, ct))
            {
                var data = NativeMediaOptions.SafeResult(JsonSerializer.Deserialize<JsonElement>(json, Json), key);
                switch (kind)
                {
                    case "meta" when rate is null:
                        rate = ReadRate(Property(data, "sample_rate"));
                        yield return new(kind, data, rate.Value, Headers: upstream);
                        break;
                    case "audio" when rate is { } sampleRate:
                        var audio = String(data, "pcm_b64");
                        ValidateAudio(audio, pcm: true);
                        yield return new(kind, data, sampleRate, audio);
                        break;
                    case "end" when rate is { } finalRate && ReadRate(Property(data, "sample_rate")) == finalRate:
                        _ = Property(Property(data, "usage"), "input_chars") is { ValueKind: JsonValueKind.Number } usage && usage.TryGetInt64(out var chars) && chars >= 0
                            ? chars : throw new JsonException("Invalid KalpaLabs usage.");
                        yield return new(kind, data, finalRate);
                        yield break;
                    case "error": throw new IOException("KalpaLabs speech stream failed.");
                    case "meta" or "audio" or "end": throw new JsonException("Invalid KalpaLabs speech event sequence.");
                    default:
                        if (rate is not null) yield return new(kind ?? "message", data, rate.Value);
                        break;
                }
            }
            throw new IOException("KalpaLabs speech stream ended without a terminal event.");
        }

        yield return new("meta", JsonSerializer.SerializeToElement(new { sample_rate = plan.Rate, headers = upstream }, Json), plan.Rate, Headers: upstream);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var chunk = new byte[8193];
        var pending = 0;
        long bytes = 0;
        while (await stream.ReadAsync(chunk.AsMemory(pending), ct) is > 0 and var read)
        {
            var available = read + pending;
            var whole = available & ~1;
            var audio = whole == 0 ? null : Convert.ToBase64String(chunk, 0, whole);
            pending = available - whole;
            if (pending != 0) chunk[0] = chunk[whole];
            bytes += whole;
            if (audio is not null) yield return new("audio", JsonSerializer.SerializeToElement(new { pcm_b64 = audio }, Json), plan.Rate, audio);
        }
        if (pending != 0 || bytes == 0) throw new IOException("KalpaLabs returned empty or incomplete PCM audio.");
        yield return new("end", JsonSerializer.SerializeToElement(new { sample_rate = plan.Rate, bytes, headers = upstream }, Json), plan.Rate);
    }
}
