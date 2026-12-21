using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.InferenceClub;

internal sealed partial class InferenceClubProvider
{
    private static readonly HashSet<string> TranscriptionControls = new(StringComparer.OrdinalIgnoreCase) { "model", "file", "stream" };

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct); // The gateway frames completed audio for streaming callers.

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => MediaDeadlineAsync<HttpResponseMessage>(async token =>
        {
            if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("InferenceClub requires speech text or a music prompt.");
            var entry = (await CatalogAsync(token)).FirstOrDefault(entry => entry.Model.Id == request.Model && entry.Model.Type == "speech")
                ?? throw new ProviderRequestException("Select an InferenceClub speech or music model.", 422);
            var music = entry.SpeechPath == "music/generations";
            var body = MediaPayload(request, request.AdditionalProperties, "model", "input", "stream_format", "stream");
            Set(body, "model", request.Model);
            Set(body, music ? "prompt" : "input", request.Input);
            if (music && body.Remove("response_format", out var format)) Set(body, "audio_format", format);
            var key = ApiKey();
            using var client = CreateClient();
            using var upstream = await SendAsync(client, HttpMethod.Post, entry.SpeechPath, JsonBody(body), "Bearer", key, headers, token);
            var safeHeaders = SafeResult(JsonSerializer.SerializeToElement(NativeHttp.SafeResponseMetadataHeaders(upstream), Json), key);
            var mime = upstream.Content.Headers.ContentType?.MediaType;
            byte[] audio;
            JsonElement metadata;
            if (mime?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) == true)
            {
                await upstream.Content.LoadIntoBufferAsync(AudioLimit, token);
                audio = await upstream.Content.ReadAsByteArrayAsync(token);
                metadata = safeHeaders;
            }
            else
            {
                var raw = await WaitForResultAsync(client, await MediaJsonAsync(upstream, token), key, headers, token);
                var urls = Outputs(raw).Select(item => String(item, "url")).OfType<string>().ToArray();
                if (urls.Length == 0) throw new JsonException("InferenceClub returned no audio URL.");
                var asset = PublicMediaDelivery.RequirePublicHttpsUri(urls[0]);
                var fallback = (StringField(body, music ? "audio_format" : "response_format") ?? Path.GetExtension(asset.AbsolutePath).TrimStart('.')) switch
                {
                    "wav" => "audio/wav", "ogg" or "opus" => "audio/ogg", "flac" => "audio/flac", "aac" => "audio/aac", "pcm" => "audio/pcm", _ => "audio/mpeg"
                };
                (var base64, mime) = await DownloadAsync(urls[0], fallback, AudioLimit, key, token);
                audio = Convert.FromBase64String(base64);
                metadata = SafeMediaResult(raw, key, urls);
            }
            if (audio.Length == 0) throw new JsonException("InferenceClub returned empty audio.");
            return new SpeechProviderResponse(new ByteArrayContent(audio) { Headers = { ContentType = new(mime) } }, Metadata(Id, metadata))
                { ResponseBody = metadata, ResponseHeaders = safeHeaders.Deserialize<Dictionary<string, string>>(Json) };
        }, ct);

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => MediaDeadlineAsync(async token =>
        {
            var body = Read(Id, options, TranscriptionControls, legacyMetadata: true);
            SetIfPresent(body, "language", string.IsNullOrWhiteSpace(language) ? null : language);
            var key = ApiKey();
            var (raw, responseHeaders) = await TranscriptAsync(model, audio, mediaType, fileName, body, key, headers, token);
            var safe = SafeResult(raw, key);
            return new TranscriptionResponse
            {
                Text = String(safe, "text") ?? throw new JsonException("InferenceClub returned no transcription text."),
                Language = String(safe, "language"), DurationInSeconds = Number(safe, "duration") ?? Number(Property(safe, "usage"), "seconds"),
                Segments = Array(Property(safe, "segments")).Select(segment => new TranscriptionSegment
                {
                    Text = String(segment, "text") ?? throw new JsonException("InferenceClub returned a segment with no text."),
                    StartSecond = Number(segment, "start") ?? throw new JsonException("Missing InferenceClub segment start."),
                    EndSecond = Number(segment, "end") ?? throw new JsonException("Missing InferenceClub segment end.")
                }).ToArray(),
                ProviderMetadata = Metadata(Id, safe), Response = new() { ModelId = $"{Id}/{model}", Timestamp = DateTime.UtcNow, Body = safe, Headers = responseHeaders }
            };
        }, ct);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers,
        CancellationToken ct) => MediaDeadlineAsync(async token =>
    {
        if (request["stream"] is { Count: > 0 } stream && stream.ToString() != "false")
            throw new ProviderRequestException("InferenceClub does not support streaming transcription.", 422);
        if (request.Files.GetFile("file") is not { Length: > 0 } file) throw new ProviderRequestException("InferenceClub requires an audio file.");
        if (file.Length > AudioLimit) throw new ProviderRequestException("InferenceClub transcription exceeds the audio size limit.", 413);
        var options = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (name, value) in request)
        {
            if (TranscriptionControls.Contains(name)) continue;
            if (name is "providerMetadata" or "providerOptions" or Id)
            {
                try { options[name] = JsonSerializer.Deserialize<JsonElement>(value.ToString()); }
                catch (JsonException) { throw new ProviderRequestException($"'{name}' must be valid JSON."); }
            }
            else if (name is "timestamp_granularities" or "timestamp_granularities[]")
            {
                var previous = options.GetValueOrDefault("timestamp_granularities");
                options["timestamp_granularities"] = JsonSerializer.SerializeToElement(Array(previous).Select(item => item.GetString()).Concat(value.ToArray()), Json);
            }
            else options[name] = JsonSerializer.SerializeToElement(value.Count == 1 ? value[0] : value.ToString(), Json);
        }
        var body = Read(Id, options, TranscriptionControls, legacyMetadata: true);
        var key = ApiKey();
        await using var audio = file.OpenReadStream();
        var (raw, _) = await TranscriptAsync(model, audio, file.ContentType, file.FileName, body, key, headers, token);
        return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = System.Net.Http.Json.JsonContent.Create(SafeResult(raw, key), options: Json) };
    }, ct);

    private async Task<(JsonElement Raw, Dictionary<string, string> Headers)> TranscriptAsync(string model, Stream audio, string mediaType,
        string fileName, Dictionary<string, JsonElement> body, string key, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (body.TryGetValue("response_format", out var format) &&
            (format.ValueKind != JsonValueKind.String || format.GetString() is not ("json" or "verbose_json")))
            throw new ProviderRequestException("InferenceClub transcription supports json and verbose_json only.", 422);
        body.TryAdd("response_format", JsonSerializer.SerializeToElement("json"));
        Set(body, "model", model);
        if (audio.CanSeek && audio.Length - audio.Position > AudioLimit) throw new ProviderRequestException("InferenceClub transcription exceeds the audio size limit.", 413);
        using var form = new MultipartFormDataContent();
        AddMultipartFields(form, body);
        using var buffered = new MemoryStream();
        var chunk = new byte[32 * 1024];
        while (await audio.ReadAsync(chunk, ct) is > 0 and var count)
        {
            if (buffered.Length + count > AudioLimit) throw new ProviderRequestException("InferenceClub transcription exceeds the audio size limit.", 413);
            buffered.Write(chunk, 0, count);
        }
        if (buffered.Length == 0) throw new ProviderRequestException("InferenceClub requires a nonempty audio file.");
        buffered.Position = 0;
        AddFile(form, "file", buffered, mediaType, fileName);
        using var client = CreateClient();
        using var response = await SendAsync(client, HttpMethod.Post, "audio/transcriptions", form, "Bearer", key, headers, ct);
        var raw = await MediaJsonAsync(response, ct);
        if (String(raw, "text") is null) throw new JsonException("InferenceClub returned no transcription text.");
        var safeHeaders = SafeResult(JsonSerializer.SerializeToElement(NativeHttp.SafeResponseMetadataHeaders(response), Json), key);
        return (raw, safeHeaders.Deserialize<Dictionary<string, string>>(Json)!);
    }

    private static double? Number(JsonElement node, string name)
        => Property(node, name) is { ValueKind: JsonValueKind.Number } number && number.TryGetDouble(out var value) && double.IsFinite(value) ? value : null;
}
