using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class CrazyrouterProvider
{
    private const int MediaLimit = 32 * 1024 * 1024;
    private const string ImagePath = "images/generations";
    private static readonly string[] PollControls =
        ["poll_interval_seconds", "pollIntervalSeconds", "poll_timeout_minutes", "pollTimeoutMinutes", "poll_max_attempts", "pollMaxAttempts"];
    private static readonly HashSet<string> SpeechReserved = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "voice", "speed", "response_format", "instructions", "language", "stream_format", "stream" };

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = ImageBody(request, false);
        var key = ApiKey();
        using var client = CreateClient();
        var raw = await NativeHttp.PostAsync<Dictionary<string, JsonElement>, JsonElement>(client, ImagePath, body, NativeHttp.Bearer(key), headers, Json, ct);
        var result = CompatibleImageGeneration.ReadResult(NativeMediaOptions.SafeResult(raw, key), Id, request.OutputFormat ?? "png", wrapProviderMetadata: true);
#pragma warning disable CS0618 // Crazyrouter supports the legacy URL vs inline response format.
        if (request.ResponseFormat != "url")
        {
            using var delivery = CreateClient(Assets);
            await CompatibleImageGeneration.InlineImagesAsync(delivery, result, ct);
        }
#pragma warning restore CS0618
        return result;
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var body = ImageBody(request, true);
        var key = ApiKey();
        using var client = CreateClient();
        await foreach (var item in NativeHttp.StreamAsync<Dictionary<string, JsonElement>, JsonElement>(client, ImagePath, body,
            NativeHttp.Bearer(key), headers, Json, part => String(part, "type") is "image_generation.completed" or "error" || Property(part, "error").ValueKind == JsonValueKind.Object, ct))
            yield return NativeMediaOptions.SafeResult(item, key);
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw UnsupportedEdit();

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw UnsupportedEdit();

    private static ProviderRequestException UnsupportedEdit() => new("Crazyrouter does not support the OpenAI image edits route.", 422);

    private static Dictionary<string, JsonElement> ImageBody(OpenAIImageGenerationRequest request, bool stream)
    {
        if (string.IsNullOrWhiteSpace(request.Model) || string.IsNullOrWhiteSpace(request.Prompt) || request.N is <= 0 || stream && request.N > 1)
            throw new ProviderRequestException("Crazyrouter image generation needs a model, a prompt, and a positive image count (one when streaming).");
        return NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true);
    }

    internal static bool IsSuno(string model) => model.Equals("suno", StringComparison.OrdinalIgnoreCase);

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (IsSuno(request.Model)) return await SunoAsync(request, headers, ct);
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("Crazyrouter speech requires input text.");
        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechReserved);
        var hints = NativeMediaOptions.Read(Id, request.AdditionalProperties, new HashSet<string>());
        var voice = request.Voice ?? String(Element(hints), "voice");
        if (string.IsNullOrWhiteSpace(voice)) throw new ProviderRequestException("Crazyrouter speech requires a voice.");
        var format = (request.ResponseFormat ?? String(Element(hints), "response_format") ?? "mp3").Trim().ToLowerInvariant();
        NativeMediaOptions.Set(options, "model", request.Model);
        NativeMediaOptions.Set(options, "input", request.Input);
        NativeMediaOptions.Set(options, "voice", voice);
        NativeMediaOptions.Set(options, "response_format", format);
        if (request.Speed is { } speed) NativeMediaOptions.Set(options, "speed", speed);
        else if (hints.TryGetValue("speed", out var nativeSpeed)) options["speed"] = nativeSpeed;
        if (request.Instructions is { } instructions) NativeMediaOptions.Set(options, "instructions", instructions);
        if (request.StreamFormat is { } stream) NativeMediaOptions.Set(options, "stream_format", stream);

        var key = ApiKey();
        using var client = CreateClient();
        var response = await SendAsync(client, HttpMethod.Post, "audio/speech", JsonContent.Create(options, options: Json), "Bearer", key, headers, ct);
        if (request.StreamFormat == "sse" && response.Content.Headers.ContentType?.MediaType == "text/event-stream") return response;
        using (response)
        {
            var mime = response.Content.Headers.ContentType?.MediaType;
            if (mime is null or "application/octet-stream") mime = AudioMime(format);
            if (!mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)) throw new IOException("Crazyrouter did not return speech audio.");
            if (response.Content.Headers.ContentLength > MediaLimit) throw new ProviderRequestException("Crazyrouter audio output exceeds the gateway size limit.", 413);
            await using var audio = await response.Content.ReadAsStreamAsync(ct);
            var data = await BoundedBase64Async(audio, MediaLimit, ct);
            return Speech(data, mime, new { headers = NativeHttp.SafeResponseMetadataHeaders(response), status = (int)response.StatusCode }, key);
        }
    }

    private async Task<HttpResponseMessage> SunoAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.StreamFormat == "sse") throw new ProviderRequestException("Crazyrouter Suno delivers completed audio, not an event stream.", 422);
        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechReserved);
        var interval = Control(options, 10, 1, 60, PollControls[0], PollControls[1]);
        var minutes = Control(options, 5, 1, 15, PollControls[2], PollControls[3]);
        var attempts = Control(options, 900, 1, 900, PollControls[4], PollControls[5]);
        foreach (var name in options.Keys.Where(key => PollControls.Contains(key, StringComparer.OrdinalIgnoreCase)).ToArray()) options.Remove(name);
        var fields = Element(options);
        if (string.IsNullOrWhiteSpace(String(fields, "prompt")) && string.IsNullOrWhiteSpace(String(fields, "gpt_description_prompt")))
        {
            if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("Crazyrouter Suno needs input text or a native prompt.");
            NativeMediaOptions.Set(options, "gpt_description_prompt", request.Input);
        }
        options.TryAdd("mv", Element("chirp-v4"));

        var key = ApiKey();
        using var client = CreateClient();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(minutes));
        var token = deadline.Token;
        try
        {
            var (submit, _) = await NativeHttp.PostJsonAsync(client, "/suno/submit/music", options, NativeHttp.Bearer(key), headers, Json, token);
            var id = String(submit, "result");
            if (id is not { Length: > 0 and <= 256 } || id is "." or ".." || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
                throw new JsonException("Crazyrouter Suno did not return a valid task ID.");
            var path = $"/suno/fetch/{Uri.EscapeDataString(id)}";
            for (var attempt = 0; attempt < attempts; attempt++)
            {
                using var poll = await SendAsync(client, HttpMethod.Get, path, null, "Bearer", key, headers, token);
                var raw = await NativeHttp.ReadAsync<JsonElement>(poll, Json, token);
                var task = Property(raw, "data");
                var status = String(task, "status")?.ToLowerInvariant();
                if (status is "error" or "failed") throw new ProviderRequestException("Crazyrouter Suno task failed.", 422);
                if (status == "complete")
                {
                    var clips = Array(Property(task, "data")).ToArray();
                    var url = clips.Where(clip => String(clip, "status")?.ToLowerInvariant() is null or "" or "complete")
                        .Select(clip => String(clip, "audio_url")).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))
                        ?? throw new JsonException("Crazyrouter Suno task completed without audio.");
                    var wav = request.ResponseFormat?.Equals("wav", StringComparison.OrdinalIgnoreCase) == true;
                    var asset = wav && url.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase) ? url[..^4] + ".wav" : url;
                    using var delivery = CreateClient(Assets);
                    var (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, asset, wav ? "audio/wav" : "audio/mpeg", MediaLimit, token);
                    var safe = raw;
                    foreach (var clip in clips)
                        if (String(clip, "audio_url") is { } clipUrl) safe = NativeMediaOptions.SafeResult(safe, key, clipUrl);
                    return Speech(data, mime, new { task_id = String(task, "task_id") ?? id, status, submit, raw = safe,
                        headers = NativeHttp.SafeResponseMetadataHeaders(poll) }, key);
                }
                if (attempt + 1 < attempts) await Task.Delay(TimeSpan.FromSeconds(interval), token);
            }
            throw new ProviderRequestException("Crazyrouter Suno reached its polling limit.", 504);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        { throw new ProviderRequestException("Crazyrouter Suno timed out.", 504); }
    }

    private static SpeechProviderResponse Speech(string data, string mime, object metadata, string key)
    {
        if (data.Length == 0) throw new IOException("Crazyrouter returned empty audio.");
        var content = new ByteArrayContent(Convert.FromBase64String(data));
        content.Headers.ContentType = new MediaTypeHeaderValue(mime);
        return new(content, NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeResult(Element(metadata), key)));
    }

    private static int Control(Dictionary<string, JsonElement> options, int fallback, int min, int max, params string[] names)
    {
        foreach (var name in names)
            if (options.TryGetValue(name, out var value))
                return int.TryParse(value.ToString(), out var number) && number >= min && number <= max ? number
                    : throw new ProviderRequestException($"Crazyrouter {name} must be an integer between {min} and {max}.");
        return fallback;
    }

    private static string AudioMime(string format) => format switch
    {
        "wav" => "audio/wav", "ogg" or "opus" => "audio/ogg", "aac" => "audio/aac", "flac" => "audio/flac", "pcm" or "pcm16" => "audio/pcm",
        _ => "audio/mpeg"
    };
    private static JsonElement Element<T>(T value) => JsonSerializer.SerializeToElement(value, Json);
}
