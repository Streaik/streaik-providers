using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class VolinkProvider : IImageProvider, IStreamingImagesProvider, ISpeechProvider, IStreamingSpeechEventsProvider
{
    private static readonly HashSet<string> ImageAliases = new(StringComparer.OrdinalIgnoreCase)
        { "image", "image[]", "images", "mask", "imageFiles", "maskFile", "files", "aspect_ratio", "aspectRatio", "seed" };
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "voice", "response_format", "instructions", "speed", "stream", "stream_format", "language" };

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ReadImageAsync("images/generations", ImageContent(request, false), request.OutputFormat, headers, ct);

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ReadImageAsync("images/edits", ImageContent(request, false, request), request.OutputFormat, headers, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ReadImagesStreamAsync("images/generations", () => ImageContent(request, true), headers, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ReadImagesStreamAsync("images/edits", () => ImageContent(request, true, request), headers, ct);

    private static HttpContent ImageContent<T>(T request, bool stream, OpenAIImageEditRequest? edit = null)
    {
        var fields = NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);
        foreach (var alias in fields.Keys.Where(ImageAliases.Contains).ToArray()) fields.Remove(alias);
        if (!fields.TryGetValue("prompt", out var prompt) || prompt.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(prompt.GetString()))
            throw new ProviderRequestException("Volink images require a prompt.");
        if (edit is null) return JsonContent.Create(fields, options: Json);
        if ((edit.Images?.Length ?? 0) + (edit.ImageFiles?.Length ?? 0) == 0)
            throw new ProviderRequestException("Volink image edits require a source image.");
        if (edit.Images is { Length: > 0 }) NativeMediaOptions.Set(fields, "images", edit.Images);
        if (edit.MaskFile is null && edit.Mask is not null) NativeMediaOptions.Set(fields, "mask", edit.Mask);
        if (edit.ImageFiles?.Length is not > 0 && edit.MaskFile is null) return JsonContent.Create(fields, options: Json);

        var form = new MultipartFormDataContent();
        try
        {
            foreach (var (name, value) in fields)
                form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);
            foreach (var file in edit.ImageFiles ?? []) AddFile(form, "image[]", file);
            if (edit.MaskFile is { } mask) AddFile(form, "mask", mask);
            return form;
        }
        catch { form.Dispose(); throw; }
    }

    private async Task<OpenAIImagesResponse> ReadImageAsync(string path, HttpContent content, string? format,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var outbound = new HttpRequestMessage(HttpMethod.Post, path) { Content = content };
        var key = ApiKey();
        outbound.Headers.Authorization = new("Bearer", key);
        NativeHttp.ApplyHeaders(outbound, headers);
        using var client = CreateClient();
        using var response = await NativeHttp.SendAsync(client, outbound, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        return CompatibleImageGeneration.ReadResult(NativeMediaOptions.SafeResult(raw, key), Id, format ?? "png", wrapProviderMetadata: true);
    }

    private async IAsyncEnumerable<JsonElement> ReadImagesStreamAsync(string path, Func<HttpContent> content,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var key = ApiKey();
        using var outbound = new HttpRequestMessage(HttpMethod.Post, path) { Content = content() };
        outbound.Headers.Authorization = new("Bearer", key);
        outbound.Headers.Accept.ParseAdd("text/event-stream");
        NativeHttp.ApplyHeaders(outbound, headers);
        using var client = CreateClient();
        using var response = await NativeHttp.SendAsync(client, outbound, ct);
        await foreach (var (eventName, data) in NativeHttp.ReadNamedSseAsync(response, ct))
        {
            if (data == "[DONE]") break;
            var frame = JsonSerializer.Deserialize<JsonElement>(data, Json);
            if (frame.ValueKind != JsonValueKind.Object) throw new JsonException("Invalid Volink image event.");
            var jsonType = String(frame, "type");
            var type = jsonType ?? eventName;
            if (type is "error") throw new IOException("Volink image stream failed.");
            if (jsonType is null && type is not null)
            {
                var typed = ToObject(frame);
                typed["type"] = type;
                frame = JsonSerializer.SerializeToElement(typed, Json);
            }
            yield return NativeMediaOptions.SafeResult(frame, key);
            if (type is "image_generation.completed" or "image_edit.completed") yield break;
        }
        throw new IOException("Volink image stream ended without completion.");
    }

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (payload, format) = SpeechPayload(request, sse: false);
        var auth = ChatAuth();
        return SpeechWire.SendAsync(CreateClient(), Id, payload, auth, headers, format, false, ct);
    }

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ReadSpeechStreamAsync(request, includeRaw: false, headers, ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Text is not { Length: > 0 } || request.Text.Any(part => part is null || part.Type != "text" || part.Text is null))
            throw new ProviderRequestException("Volink speech requires text parts.");
        var voice = request.Text.Select(part => part.Voice).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? request.Voice;
        if (request.Text.Any(part => part.Voice is { } partVoice && partVoice != voice))
            throw new ProviderRequestException("Volink speech supports one voice per request.", 422);
        var options = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, SpeechControls);
        foreach (var part in request.Text)
            foreach (var (name, value) in NativeMediaOptions.ReadScoped(Id, part.ProviderOptions, SpeechControls)) options[name] = value;
        return ReadSpeechStreamAsync(new AudioSpeechRequest
        {
            Model = request.Model, Input = string.Concat(request.Text.Select(part => part.Text)), Voice = voice,
            ResponseFormat = request.OutputFormat?.Type, Speed = request.Speed, Instructions = request.Instructions,
            AdditionalProperties = new() { [Id] = JsonSerializer.SerializeToElement(options, Json) }
        }, request.IncludeRawChunks == true, headers, ct);
    }

    private static (Dictionary<string, JsonElement> Payload, string Format) SpeechPayload(AudioSpeechRequest request, bool sse)
    {
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("Volink speech requires text.");
        var format = SpeechWire.Format(request.ResponseFormat);
        var fields = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        foreach (var key in fields.Keys.Where(name => name.Equals("language", StringComparison.OrdinalIgnoreCase)).ToArray()) fields.Remove(key);
        NativeMediaOptions.Set(fields, "voice", string.IsNullOrWhiteSpace(request.Voice) ? "alloy" : request.Voice);
        NativeMediaOptions.Set(fields, "response_format", format);
        NativeMediaOptions.Set(fields, "stream_format", sse ? "sse" : "audio");
        return (fields, format);
    }

    private async IAsyncEnumerable<StreamingSpeechPart> ReadSpeechStreamAsync(AudioSpeechRequest request, bool includeRaw,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var (fields, format) = SpeechPayload(request, sse: true);
        var key = ApiKey();
        using var client = CreateClient();
        using var outbound = new HttpRequestMessage(HttpMethod.Post, "audio/speech") { Content = JsonContent.Create(fields, options: Json) };
        outbound.Headers.Authorization = new("Bearer", key);
        outbound.Headers.Accept.ParseAdd("text/event-stream");
        NativeHttp.ApplyHeaders(outbound, headers);
        using var response = await NativeHttp.SendAsync(client, outbound, ct);
        yield return new SpeechStreamStartPart();
        yield return new SpeechResponseMetadataPart { ModelId = request.Model, Timestamp = DateTime.UtcNow,
            Headers = NativeHttp.SafeResponseMetadataHeaders(response) };
        var audioFormat = new AudioFormat { Type = format == "mp3" ? "audio/mpeg" : $"audio/{format}" };
        await foreach (var frame in NativeHttp.ReadSseAsync<JsonElement>(response, Json,
            frame => String(frame, "type") is "speech.audio.done" or "error", ct))
        {
            var safe = NativeMediaOptions.SafeResult(frame, key);
            if (includeRaw) yield return new SpeechRawPart { RawValue = safe };
            switch (String(safe, "type"))
            {
                case "speech.audio.delta" when String(safe, "audio") is { Length: > 0 } audio:
                    yield return new SpeechAudioPart { Audio = audio, AudioFormat = audioFormat };
                    break;
                case "speech.audio.done":
                    var usage = Property(safe, "usage");
                    yield return new SpeechFinishPart { ProviderMetadata = NativeMediaOptions.Metadata(Id, safe),
                        Usage = usage.ValueKind == JsonValueKind.Object ? new StreamingSpeechUsage
                        { InputTokens = Integer(usage, "input_tokens"), OutputTokens = Integer(usage, "output_tokens") } : null };
                    yield break;
                case "error": throw new IOException("Volink speech stream failed.");
            }
        }
        throw new IOException("Volink speech stream ended without completion.");
    }
}
