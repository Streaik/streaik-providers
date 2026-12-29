using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;
using static Streaik.Providers.HttpSpeechMedia;

namespace Streaik.Providers;

public static class SmAIRegistration
{
    public static IServiceCollection AddSmAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SmAIProvider.Id, "https://api.withsm.ai/v1/");
        return services.AddProvider<SmAIProvider>(SmAIProvider.Id, "X-Request-ID", "X-TTS-Dialect");
    }
}

internal sealed class SmAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, ISpeechProvider, ITranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "sm";
    private const string SpeechModel = "sm-tts-v1";
    private static readonly string[] Voices = ["yara", "sherine", "nawaf", "yara_en"];
    private static readonly HashSet<string> Controls = ["file", "model", "stream"];

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct))
        {
            yield return model;
            if (model.Id == SpeechModel)
                foreach (var voice in Voices)
                    yield return new() { Id = $"{SpeechModel}/{voice}", Name = voice, OwnedBy = Id, Type = "speech", Tags = ["voice"] };
        }
    }

    public bool IsSpeechModel(string model) => model == SpeechModel || model.Split('/') is [SpeechModel, var voice] && Voices.Contains(voice);
    public bool IsTranscriptionModel(string model) => model is "sm-asr-v1" or "sm-asr-v2";

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model) || request.Input is not { Length: > 0 and <= 51200 } || request.Instructions is not null
            || request.StreamFormat is not (null or "audio")) throw new ProviderRequestException("Invalid SM.AI speech request.", 422);
        var body = SpeechPayload(Id, request);
        body.Remove("model");
        if (request.Model != SpeechModel) body["voice"] = request.Model[(SpeechModel.Length + 1)..];
        // Leave voice absent for dialect-based selection. Explicit cloned voice IDs are valid too.
        if (body["response_format"]?.ToString() is { } format)
            body["response_format"] = format switch
            {
                "audio/mpeg" or "audio/mp3" => "mp3", "audio/wav" => "wav", "audio/pcm" => "pcm",
                "audio/opus" => "opus", "audio/flac" => "flac", "audio/aac" => "aac",
                "mp3" or "wav" or "pcm" or "opus" or "flac" or "aac" => format,
                _ => throw new ProviderRequestException("Unsupported SM.AI speech format.", 422)
            };
        using var client = clients.CreateClient(Id);
        using var response = await SendAsync(client, HttpMethod.Post, "tts/audio/speech", JsonContent.Create(body), "Bearer", RequiredKey(credentials, Id), headers, ct);
        var captured = AudioHeaders(response, "X-Normalized", "X-Normalization-Dialect", "X-Normalized-Text");
        var usage = JsonSerializer.SerializeToElement(new { input_characters = request.Input.Length });
        return BinarySpeech(response, captured, Metadata(Id, new { headers = captured }), usage);
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Unknown SM.AI ASR model.", 422);
        var fields = Read(Id, options, Controls);
        var diarize = fields.GetValueOrDefault("diarize").ToString().ToLowerInvariant() switch
        {
            "true" => true, "" or "false" => false, _ => throw new ProviderRequestException("Expected boolean diarize.")
        };
        var format = StringOption(fields, "response_format") ?? "json";
        if (diarize && (model != "sm-asr-v1" || format is not ("json" or "verbose_json") || fields.ContainsKey("prompt") || fields.ContainsKey("temperature")))
            throw new ProviderRequestException("SM.AI diarization requires ASR v1 and JSON, without prompt or temperature.", 422);
        using var form = new MultipartFormDataContent();
        AddFile(form, "file", audio, mediaType, fileName);
        void Field(string name, string value) => form.Add(new StringContent(value), name);
        if ((language ?? StringOption(fields, "language")) is { Length: > 0 } lang) Field("language", lang);
        if (diarize) Field("diarize", "true");
        else
        {
            Field("model", model);
            foreach (var name in new[] { "prompt", "temperature", "response_format" })
                if (fields.TryGetValue(name, out var value)) Field(name, value.ToString());
            foreach (var name in new[] { "timestamp_granularities", "timestamp_granularities[]" })
                if (fields.TryGetValue(name, out var detail))
                    foreach (var value in detail.ValueKind == JsonValueKind.Array ? Array(detail) : [detail])
                        Field("timestamp_granularities[]", value.ToString());
        }
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var response = await SendAsync(client, HttpMethod.Post, diarize ? "asr/transcribe" : "asr/audio/transcriptions", form, "Bearer", key, headers, ct);
        var captured = AudioHeaders(response, "X-Model-Warning");
        var body = format is "text" or "srt" or "vtt"
            ? JsonSerializer.SerializeToElement(new { text = await response.Content.ReadAsStringAsync(ct) })
            : SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key);
        var items = Property(body, "segments");
        var text = String(body, "text") ?? (diarize && items.ValueKind == JsonValueKind.Array
            ? string.Join(' ', Array(items).Select(s => String(s, "text"))) : throw new JsonException("Missing SM.AI transcript."));
        var result = Transcript(Id, body, text, String(body, "language") ?? language, Number(body, "duration"),
            Segments(items, diarize ? "start_time" : "start", diarize ? "end_time" : "end").ToArray(), response);
        result.Response.Headers = captured;
        var words = diarize ? Array(items).SelectMany(s => Array(Property(s, "words"))) : Array(Property(body, "words"));
        result.Words = words.Select(w => new TranscriptionSegment { Text = String(w, "word") ?? "",
            StartSecond = Number(w, diarize ? "start_time" : "start") ?? 0, EndSecond = Number(w, diarize ? "end_time" : "end") ?? 0 }).ToArray();
        var native = ToObject(body);
        native["headers"] = JsonSerializer.SerializeToNode(captured);
        if (diarize) native["model"] ??= "sm-asr-v1";
        result.ProviderMetadata = Metadata(Id, native);
        result.Usage = UsageCounts(body, "duration") ?? JsonSerializer.SerializeToElement(new { output_characters = text.Length });
        return result;
    }
}
