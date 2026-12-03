using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class NagaAIProvider
{
    private static readonly HashSet<string> ImageControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "stream", "partial_images", "image", "image[]", "images", "mask", "files" };
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "stream", "stream_format", "language" };
    private readonly CompatibleTranscriptionEndpoints _transcription = new(clients, credentials, Id, "audio/transcriptions",
        includeResponseMetadata: true, batchResponseFormat: "json");

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = ImageFields(request, request.Model, request.Prompt);
        fields.TryAdd("response_format", JsonSerializer.SerializeToElement("b64_json"));
        using var client = CreateClient();
        var (body, _) = await NativeHttp.PostJsonAsync(client, "images/generations", fields, ChatAuth(), headers, Json, ct);
        return CompatibleImageGeneration.ReadResult(body, Id, ImageFormat(fields));
    }

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if ((request.ImageFiles?.Length ?? 0) + (request.Images?.Length ?? 0) == 0)
            throw new ProviderRequestException("NagaAI image editing requires at least one image.");
        var fields = ImageFields(request, request.Model, request.Prompt);
        fields.TryAdd("response_format", JsonSerializer.SerializeToElement("b64_json"));
        using var form = new MultipartFormDataContent();
        AddFields(form, JsonSerializer.SerializeToNode(fields, Json)!.AsObject());
        foreach (var file in request.ImageFiles ?? []) AddFile(form, "image[]", file);
        foreach (var image in request.Images ?? []) AddDataImage(form, "image[]", image.ImageUrl);
        if (request.MaskFile is { } mask) AddFile(form, "mask", mask);
        else if (request.Mask is { } inlineMask) AddDataImage(form, "mask", inlineMask.ImageUrl);
        using var client = CreateClient();
        var body = await JsonAsync<JsonElement>(client, HttpMethod.Post, "images/edits", form, "Bearer", ApiKey(), headers, ct);
        return CompatibleImageGeneration.ReadResult(body, Id, ImageFormat(fields));
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompleteImagesAsync(GenerateImageAsync(request, headers, ct), false, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompleteImagesAsync(EditImageAsync(request, headers, ct), true, ct);

    private async IAsyncEnumerable<JsonElement> CompleteImagesAsync(Task<OpenAIImagesResponse> pending, bool edit, [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await pending;
        using var delivery = CreateClient();
        foreach (var image in result.Data ?? [])
        {
            ct.ThrowIfCancellationRequested();
            yield return await CompatibleImageGeneration.CompleteAsStreamAsync(delivery, new()
            {
                Data = [image], Created = result.Created, Background = result.Background, OutputFormat = result.OutputFormat,
                Quality = result.Quality, Size = result.Size, Usage = result.Usage, AdditionalProperties = result.AdditionalProperties
            }, edit, ct);
        }
    }

    private static Dictionary<string, JsonElement> ImageFields<T>(T request, string model, string prompt)
    {
        var source = JsonSerializer.SerializeToElement(request, Json);
        var fields = NativeMediaOptions.Read(Id, source.Deserialize<Dictionary<string, JsonElement>>(), ImageControls);
        if (fields.Remove("responseFormat", out var responseFormat)) fields.TryAdd("response_format", responseFormat);
        if (fields.Remove("outputFormat", out var outputFormat)) fields.TryAdd("output_format", outputFormat);
        foreach (var property in Json.GetTypeInfo(typeof(T)).Properties.Where(property => !property.IsExtensionData && !ImageControls.Contains(property.Name)))
            if (source.TryGetProperty(property.Name, out var value) && value.ValueKind != JsonValueKind.Null)
                NativeMediaOptions.Set(fields, property.Name, value);
        NativeMediaOptions.Set(fields, "model", model);
        NativeMediaOptions.Set(fields, "prompt", prompt);
        return fields;
    }

    private static string ImageFormat(Dictionary<string, JsonElement> fields)
        => fields.GetValueOrDefault("output_format") is { ValueKind: JsonValueKind.String } value ? value.GetString()! : "png";

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechControls);
        var options = JsonSerializer.SerializeToElement(fields, Json);
        var voice = request.Voice ?? String(options, "voice");
        if (string.IsNullOrWhiteSpace(voice)) throw new ProviderRequestException("NagaAI speech requires a voice.");
        var format = request.ResponseFormat ?? String(options, "response_format") ?? String(options, "responseFormat");
        fields.Remove("responseFormat");
        NativeMediaOptions.Set(fields, "model", request.Model);
        NativeMediaOptions.Set(fields, "input", request.Input);
        NativeMediaOptions.Set(fields, "voice", voice);
        if (format is not null) NativeMediaOptions.Set(fields, "response_format", format);
        if (request.Speed is { } speed) NativeMediaOptions.Set(fields, "speed", speed);
        if (request.Instructions is { } instructions) NativeMediaOptions.Set(fields, "instructions", instructions);

        using var client = CreateClient();
        using var upstream = await SendAsync(client, HttpMethod.Post, "audio/speech", JsonContent.Create(fields, options: Json), "Bearer", ApiKey(), headers, ct);
        var audio = upstream.Content;
        var mime = audio.Headers.ContentType?.MediaType;
        if (mime is null or "application/octet-stream")
            audio.Headers.ContentType = new MediaTypeHeaderValue(mime = format?.ToLowerInvariant() switch
            {
                "opus" => "audio/opus", "aac" => "audio/aac", "flac" => "audio/flac", "wav" => "audio/wav",
                "pcm" => "audio/pcm", _ => "audio/mpeg"
            });
        if (!mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) || audio.Headers.ContentLength == 0)
            throw new IOException("NagaAI returned no usable speech audio.");
        var metadata = NativeMediaOptions.Metadata(Id, new { response_format = format, mime_type = mime,
            content_length = audio.Headers.ContentLength, headers = NativeHttp.SafeResponseMetadataHeaders(upstream) });
        upstream.Content = null;
        return new SpeechProviderResponse(audio, metadata);
    }

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _transcription.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _transcription.NativeAsync(model, request, headers, ct, emulateStreaming: true, bracketArrays: true);

    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _transcription.StreamAsync(request, headers, ct, emulateStreaming: true);
}
