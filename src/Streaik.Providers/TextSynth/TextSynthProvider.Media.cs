using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.TextSynth;

internal sealed partial class TextSynthProvider
{
    private const string Image = "stable_diffusion";
    private const string Speech = "parler_tts_large";
    private const string Transcription = "whisper_large_v3";
    private static readonly string[] Voices = ["Will", "Eric", "Laura", "Alisa", "Patrick", "Rose", "Jerry", "Jordan", "Lauren", "Jenna",
        "Karen", "Rick", "Bill", "James", "Yann", "Emily", "Anna", "Jon", "Brenda", "Barbara"];
    private static readonly HashSet<string> ImageControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "stream", "response_format", "output_format", "partial_images", "mask", "size", "n", "aspect_ratio" };
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "response_format", "stream_format", "speed", "instructions", "language" };
    private static readonly HashSet<string> TranscriptControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "file", "response_format", "stream" };

    public Task<bool> IsImageModelAsync(string model, CancellationToken ct) => Task.FromResult(model == Image);
    public bool IsSpeechModel(string model) => model == Speech || model.StartsWith(Speech + "/", StringComparison.Ordinal);
    public bool IsTranscriptionModel(string model) => model == Transcription;

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImageAsync(request.Model, request.Prompt, request.Size, request.N, Read(Id, request.AdditionalProperties, ImageControls), headers, ct);

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Mask is not null || request.MaskFile is not null)
            throw new ProviderRequestException("TextSynth image-to-image accepts a JPEG seed image, not a mask.", 422);
        if ((request.Images?.Length ?? 0) + (request.ImageFiles?.Length ?? 0) != 1)
            throw new ProviderRequestException("TextSynth image-to-image requires exactly one JPEG seed image.");
        var body = Read(Id, request.AdditionalProperties, ImageControls);
        if (request.ImageFiles?.FirstOrDefault() is { } upload)
        {
            if (upload.ContentType is not ("image/jpeg" or "image/jpg")) throw new ProviderRequestException("TextSynth requires a JPEG seed image.", 415);
            await using var stream = upload.OpenReadStream();
            Set(body, "image", await BoundedBase64Async(stream, 24 * 1024 * 1024, ct));
        }
        else
        {
            var url = request.Images![0].ImageUrl;
            const string prefix = "data:image/jpeg;base64,";
            if (url?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) != true)
                throw new ProviderRequestException("TextSynth requires an uploaded or inline JPEG seed image.", 422);
            Set(body, "image", url[prefix.Length..]);
        }
        return await ImageAsync(request.Model, request.Prompt, request.Size, request.N, body, headers, ct);
    }

    private async Task<OpenAIImagesResponse> ImageAsync(string model, string prompt, string? size, int? count,
        Dictionary<string, JsonElement> body, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (model != Image) throw new ProviderRequestException("Unsupported TextSynth image engine.", 422);
        Set(body, "prompt", prompt);
        if (body.Remove("negativePrompt", out var negativePrompt)) body.TryAdd("negative_prompt", negativePrompt);
        if (body.Remove("guidanceScale", out var guidanceScale)) body.TryAdd("guidance_scale", guidanceScale);
        if (count is not null) Map(body, "image_count", count.Value);
        if (size is not (null or "" or "auto"))
        {
            if (size.Split('x') is not [var w, var h] || !int.TryParse(w, out var width) || !int.TryParse(h, out var height))
                throw new ProviderRequestException("TextSynth image size must use WIDTHxHEIGHT.");
            Map(body, "width", width);
            Map(body, "height", height);
        }
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var raw = await NativeHttp.PostAsync<object, JsonElement>(client, Engine(Image, "text_to_image"), body, NativeHttp.Bearer(key), headers, Json, ct);
        var images = Array(Property(raw, "images")).Select(row => new OpenAIImageData
        { B64Json = String(row, "data") ?? throw new JsonException("TextSynth image omitted data.") }).ToList();
        if (images.Count == 0) throw new JsonException("TextSynth did not return any images.");
        return new() { Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), OutputFormat = "jpeg", Data = images,
            AdditionalProperties = NativeTextTask.Metadata(Id, SafeResult(raw, key)) };
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("Unsupported TextSynth speech engine.", 422);
        var body = Read(Id, request.AdditionalProperties, SpeechControls);
        var voice = request.Model.Length > Speech.Length ? request.Model[(Speech.Length + 1)..]
            : body.TryGetValue("voice", out var native) && native.ValueKind == JsonValueKind.String ? native.GetString() : request.Voice;
        var canonical = Voices.FirstOrDefault(v => v.Equals(string.IsNullOrWhiteSpace(voice) ? "Will" : voice, StringComparison.OrdinalIgnoreCase))
            ?? throw new ProviderRequestException("Unsupported TextSynth voice.", 422);
        Set(body, "voice", canonical);
        Set(body, "input", request.Input);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var message = new HttpRequestMessage(HttpMethod.Post, Engine(Speech, "speech")) { Content = JsonContent.Create(body, options: Json) };
        message.Headers.Authorization = new("Bearer", key);
        NativeHttp.ApplyHeaders(message, headers);
        using var response = await NativeHttp.SendAsync(client, message, ct);
        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        if (bytes.Length == 0) throw new IOException("TextSynth did not return speech audio.");
        var audio = new ByteArrayContent(bytes);
        audio.Headers.ContentType = new("audio/mpeg");
        return new SpeechProviderResponse(audio, Metadata(Id, new { voice = canonical, headers = NativeHttp.SafeResponseMetadataHeaders(response) }));
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Unsupported TextSynth transcription engine.", 422);
        var type = mediaType.Split(';')[0].Trim().ToLowerInvariant() switch
        {
            "audio/mpeg" or "audio/mp3" => "audio/mpeg",
            "audio/mp4" or "audio/x-m4a" => "audio/mp4",
            "video/mp4" => "video/mp4",
            "audio/wav" or "audio/x-wav" or "audio/wave" => "audio/wav",
            "audio/opus" or "audio/ogg" => "audio/opus",
            _ => throw new ProviderRequestException("TextSynth transcription accepts MP3, MP4, M4A, WAV, or Opus.", 415)
        };
        var body = Read(Id, options, TranscriptControls);
        Map(body, "language", string.IsNullOrWhiteSpace(language) ? "auto" : language);
        using var form = new MultipartFormDataContent();
        AddFields(form, JsonSerializer.SerializeToNode(body, Json)!.AsObject());
        AddFile(form, "file", audio, type, fileName);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var message = new HttpRequestMessage(HttpMethod.Post, Engine(Transcription, "transcript")) { Content = form };
        message.Headers.Authorization = new("Bearer", key);
        NativeHttp.ApplyHeaders(message, headers);
        using var response = await NativeHttp.SendAsync(client, message, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var safe = SafeResult(raw, key);
        return new() { Text = String(raw, "text") ?? throw new JsonException("Missing TextSynth transcript."),
            Language = String(raw, "language"), DurationInSeconds = Seconds(raw, "duration"),
            Segments = Array(Property(raw, "segments")).Select(row => new TranscriptionSegment
            { Text = String(row, "text") ?? "", StartSecond = Seconds(row, "start") ?? 0, EndSecond = Seconds(row, "end") ?? 0 }).ToList(),
            ProviderMetadata = Metadata(Id, safe), Response = new() { Timestamp = DateTime.UtcNow, ModelId = model, Body = safe } };
    }

    private static float? Seconds(JsonElement value, string name)
        => Property(value, name) is { ValueKind: JsonValueKind.Number } number && number.TryGetSingle(out var seconds) ? seconds : null;
}
