using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class AIBadgrProvider
{
    private static readonly HashSet<string> ImageFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "image", "images", "mask", "files", "stream", "partial_images" };
    private static readonly HashSet<string> SpeechFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "text", "stream", "stream_format" };

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => GenerateAsync(request, requireBase64: false, headers, ct);

    private async Task<OpenAIImagesResponse> GenerateAsync(OpenAIImageGenerationRequest request, bool requireBase64,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = NativeMediaOptions.Read(Id, request.AdditionalProperties, ImageFields);
        foreach (var field in ToObject(request))
            if (field.Key != "model" && field.Key != "prompt" && !ImageFields.Contains(field.Key)
                && request.AdditionalProperties?.ContainsKey(field.Key) != true)
                payload[field.Key] = JsonSerializer.SerializeToElement(field.Value, Json);
        payload["model"] = JsonSerializer.SerializeToElement(request.Model);
        payload["prompt"] = JsonSerializer.SerializeToElement(request.Prompt);
        if (requireBase64) payload["response_format"] = JsonSerializer.SerializeToElement("b64_json");
        using var client = CreateClient();
        var raw = await NativeHttp.PostAsync<object, JsonElement>(client, "images/generations", payload, Bearer(ApiKey()), headers, Json, ct);
        return CompatibleImageGeneration.ReadResult(raw, Id, request.OutputFormat ?? "png");
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        // Upstream is non-streaming; translate each completed image, not synthetic partials.
        var result = await GenerateAsync(request, requireBase64: true, headers, ct);
        var rows = result.Data!;
        if (rows.Any(row => string.IsNullOrWhiteSpace(row.B64Json))) throw new JsonException("AI Badgr did not return base64 images.");
        foreach (var image in rows)
        {
            ct.ThrowIfCancellationRequested();
            result.Data = [image];
            yield return NativeMediaOptions.CompletedImage(result, edit: false);
        }
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("AI Badgr supports image generation, not editing.", 422);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("AI Badgr supports image generation, not editing.", 422);

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechFields);
        payload["model"] = JsonSerializer.SerializeToElement(request.Model);
        payload["input"] = JsonSerializer.SerializeToElement(request.Input);
        var voice = request.Voice ?? ReadStringValue(payload.GetValueOrDefault("voice")) ?? "sarah";
        var format = request.ResponseFormat ?? ReadStringValue(payload.GetValueOrDefault("response_format")) ?? "mp3";
        payload["voice"] = JsonSerializer.SerializeToElement(voice);
        payload["response_format"] = JsonSerializer.SerializeToElement(format);
        if (request.Speed is { } speed) payload["speed"] = JsonSerializer.SerializeToElement(speed);
        if (request.Instructions is { } instructions) payload["instructions"] = JsonSerializer.SerializeToElement(instructions);
        var sse = request.StreamFormat == "sse";
        payload["stream_format"] = JsonSerializer.SerializeToElement(sse ? "sse" : "audio");
        var response = await PostAudioAsync("audio/speech", JsonContent.Create(payload, options: Json), sse, headers, ct);
        if (sse && response.Content.Headers.ContentType?.MediaType == "text/event-stream") return response;
        using (response)
        {
            if (sse) throw new JsonException("AI Badgr did not return speech events.");
            var responseHeaders = NativeHttp.SafeResponseMetadataHeaders(response);
            var audio = response.Content;
            if (audio.Headers.ContentType?.MediaType is null or "application/octet-stream")
                audio.Headers.ContentType = new(format switch
                {
                    "wav" => "audio/wav", "opus" => "audio/opus", "aac" => "audio/aac", "flac" => "audio/flac",
                    "pcm" or "pcm16" => "audio/pcm", _ => "audio/mpeg"
                });
            response.Content = null;
            return new SpeechProviderResponse(audio, NativeMediaOptions.Metadata(Id, new { headers = responseHeaders }));
        }
    }

    private async Task<HttpResponseMessage> PostAudioAsync(string path, HttpContent content, bool sse,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = content };
        request.Headers.Authorization = new("Bearer", ApiKey());
        if (sse) request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        NativeHttp.ApplyHeaders(request, headers);
        return await NativeHttp.SendAsync(client, request, ct);
    }

    private static string? ReadStringValue(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
