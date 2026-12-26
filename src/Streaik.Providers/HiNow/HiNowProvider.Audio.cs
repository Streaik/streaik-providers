using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.HiNow;

internal sealed partial class HiNowProvider
{
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "async", "stream", "stream_format", "response_format" };
    private static readonly HashSet<string> TranscriptionControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "file", "stream", "response_format", "async" };

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var audio = await SpeechAsync(request, headers, ct);
        var content = new ByteArrayContent(Convert.FromBase64String(audio.Encoded));
        content.Headers.ContentType = new(audio.Mime);
        return new SpeechProviderResponse(content, Metadata(Id, audio.Raw))
        { ResponseHeaders = audio.Headers, ResponseBody = audio.Raw };
    }

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeechEventsAsync(request, false, headers, ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Text is not { Length: > 0 } || request.Text.Any(part => part is not { Type: "text", Text: not null }))
            throw new ProviderRequestException("HiNow speech requires text parts.");
        var voice = request.Text[0].Voice ?? request.Voice;
        var options = PartOptions(request.Text[0].ProviderOptions);
        var native = JsonSerializer.SerializeToElement(options, Json);
        if (request.Text.Any(part => (part.Voice ?? request.Voice) != voice ||
            !JsonElement.DeepEquals(native, JsonSerializer.SerializeToElement(PartOptions(part.ProviderOptions), Json))))
            throw new ProviderRequestException("HiNow speech accepts one voice and configuration per request.", 422);
        return SpeechEventsAsync(new() { Model = request.Model, Input = string.Concat(request.Text.Select(part => part.Text)),
            Voice = voice, Speed = request.Speed, ResponseFormat = request.OutputFormat?.Type, AdditionalProperties = Metadata(Id, options) },
            request.IncludeRawChunks == true, headers, ct);

        Dictionary<string, JsonElement> PartOptions(IReadOnlyDictionary<string, JsonElement>? part)
        {
            var result = ReadScoped(Id, request.ProviderOptions, SpeechControls);
            foreach (var (name, value) in ReadScoped(Id, part, SpeechControls)) result[name] = value;
            return result;
        }
    }

    private async IAsyncEnumerable<StreamingSpeechPart> SpeechEventsAsync(AudioSpeechRequest request, bool includeRaw,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        // The native API returns completed audio, so emit one audio part rather than simulating incremental synthesis.
        var audio = await SpeechAsync(request, headers, ct);
        yield return new SpeechStreamStartPart();
        yield return new SpeechResponseMetadataPart { ModelId = request.Model, Timestamp = DateTime.UtcNow, Headers = audio.Headers };
        if (includeRaw) yield return new SpeechRawPart { RawValue = audio.Raw };
        yield return new SpeechAudioPart { Audio = audio.Encoded, AudioFormat = new() { Type = audio.Mime } };
        yield return new SpeechFinishPart { ProviderMetadata = Metadata(Id, audio.Raw) };
    }

    private async Task<SpeechAsset> SpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("HiNow requires speech input.");
        var body = Read(Id, request.AdditionalProperties, SpeechControls, legacyMetadata: true);
        Set(body, "model", request.Model);
        Set(body, "input", request.Input);
        Set(body, "async", false);
        if (request.Voice is { Length: > 0 } voice) Set(body, "voice", voice);
        if (request.Speed is { } speed) Set(body, "speed", speed);
        if (request.ResponseFormat is { Length: > 0 } format) Set(body, "output_format", format);

        using var client = CreateClient();
        var key = ApiKey();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "audio/speech", body, Bearer(key), headers, Json, ct);
        var data = Data(raw);
        var urls = OutputUrls(data);
        var fallback = (String(data, "format") ?? StringOption(body, "output_format"))?.ToLowerInvariant() switch
        {
            "wav" or "audio/wav" => "audio/wav", "aac" => "audio/aac", "opus" or "ogg" => "audio/ogg",
            "flac" => "audio/flac", "pcm" => "audio/pcm", _ => "audio/mpeg"
        };
        var item = (await AssetsAsync(urls.Take(1).ToArray(), "audio", fallback, AudioLimit, ct))[0];
        return new(item.Data, item.Mime, SafeMediaResult(raw, key, urls), SafeHeaders(upstream));
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = Read(Id, options, TranscriptionControls, legacyMetadata: true);
        ValidateFormNames(fields.Keys);
        if (!string.IsNullOrWhiteSpace(language)) Set(fields, "language", language);
        using var form = HttpSpeechMedia.SdkForm(model, audio, mediaType, fileName, fields);
        var (raw, responseHeaders) = await TranscriptionAsync(form, headers, ct);
        var data = Data(raw);
        return new()
        {
            Text = TranscriptText(data), Language = String(data, "language") ?? language, DurationInSeconds = HttpSpeechMedia.Number(data, "duration"),
            Segments = HttpSpeechMedia.Segments(Property(data, "segments"), "start", "end"),
            ProviderMetadata = Metadata(Id, raw), Response = new() { ModelId = model, Timestamp = DateTime.UtcNow, Body = raw, Headers = responseHeaders }
        };
    }

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Files.Count != 1 || request.Files.GetFile("file") is not { Length: > 0 })
            throw new ProviderRequestException("HiNow requires one nonempty audio file.");
        var format = request["response_format"].ToString().Trim().ToLowerInvariant();
        if (format is not ("" or "json" or "text" or "verbose_json"))
            throw new ProviderRequestException("HiNow supports json, text and verbose_json transcription output.", 422);

        var fields = new FormCollection(request.Where(p => !TranscriptionControls.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value), request.Files);
        ValidateFormNames(fields.Keys);
        using var form = HttpSpeechMedia.NativeForm(fields, model);
        var (raw, _) = await TranscriptionAsync(form, headers, ct);
        var data = Data(raw);
        var text = TranscriptText(data);
        var wire = data.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value, StringComparer.Ordinal);
        wire["text"] = text;
        if (format == "verbose_json")
        {
            wire.TryAdd("language", request["language"].ToString());
            wire.TryAdd("duration", 0);
            wire.TryAdd("segments", System.Array.Empty<object>());
        }
        HttpContent content;
        if (string.Equals(request["stream"], "true", StringComparison.OrdinalIgnoreCase))
        {
            var done = new Dictionary<string, object?> { ["type"] = "transcript.text.done", ["text"] = text };
            if (wire.TryGetValue("usage", out var usage)) done["usage"] = usage;
            if (wire.TryGetValue("logprobs", out var logprobs)) done["logprobs"] = logprobs;
            var delta = text.Length == 0 ? "" : Event(new { type = "transcript.text.delta", delta = text });
            content = new StringContent(delta + Event(done), Encoding.UTF8, "text/event-stream");
        }
        else content = format == "text" ? new StringContent(text, Encoding.UTF8, "text/plain") : JsonContent.Create(wire, options: Json);
        return new(HttpStatusCode.OK) { Content = content };

        static string Event<T>(T frame) => $"data: {JsonSerializer.Serialize(frame, Json)}\n\n";
    }

    private async Task<(JsonElement Raw, Dictionary<string, string> Headers)> TranscriptionAsync(MultipartFormDataContent form,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        var key = ApiKey();
        using var message = new HttpRequestMessage(HttpMethod.Post, "audio/transcriptions") { Content = form };
        Bearer(key)(message.Headers);
        NativeHttp.ApplyHeaders(message, headers);
        using var response = await NativeHttp.SendAsync(client, message, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        return (SafeResult(raw, key), NativeHttp.SafeResponseMetadataHeaders(response));
    }

    private static void ValidateFormNames(IEnumerable<string> names)
    {
        if (names.Any(name => name.Length > 128 || name.Length == 0 || name.Any(ch => char.IsControl(ch) || ch is '"' or '\\')
            || ProviderErrorText.IsCredentialHeader(name)))
            throw new ProviderRequestException("Invalid HiNow transcription field name.");
    }

    private static string TranscriptText(JsonElement data) => String(data, "text") ?? throw new JsonException("HiNow returned no transcript.");

    private sealed record SpeechAsset(string Encoded, string Mime, JsonElement Raw, Dictionary<string, string> Headers);
}
