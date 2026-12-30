using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class SuprsonicRegistration
{
    public static IServiceCollection AddSuprsonic(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SuprsonicProvider.Id, "https://suprsonic.ai/v1/");
        return services.AddProvider<SuprsonicProvider>(SuprsonicProvider.Id);
    }
}

internal sealed class SuprsonicProvider(IHttpClientFactory clients, IProviderCredentials credentials, TimeProvider? time = null)
    : IModelListingProvider, IImageModelRoutingProvider, ISpeechProvider, ITranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "suprsonic";
    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct) => StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct);
    public bool IsSpeechModel(string model) => model == "tts";
    public bool IsTranscriptionModel(string model) => model == "stt";
    public Task<bool> IsImageModelAsync(string model, CancellationToken ct) => Task.FromResult(model == "images");

    private async Task<JsonElement> PostAsync(string path, Dictionary<string, JsonElement> fields, CancellationToken ct)
    {
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(fields) };
        NativeHttp.Bearer(key)(request.Headers);
        static string? Error(JsonElement root) => String(Property(root, "error"), "detail") ?? String(Property(root, "error"), "message");
        using var response = await NativeHttp.SendAsync(client, request, ct, Error);
        var result = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        if (Property(result, "success").ValueKind != JsonValueKind.True || Property(result, "data").ValueKind != JsonValueKind.Object)
            throw new UpstreamHttpException(HttpStatusCode.BadGateway, ProviderErrorText.Sanitize(Error(result), [key]) ?? "Invalid Suprsonic result.");
        return result;
    }

    private JsonElement Details(JsonElement result)
    {
        // Exclude the media before materializing metadata; the inline result already owns it.
        var fields = result.EnumerateObject().Where(p => p.Name != "data").ToDictionary(p => p.Name, p => p.Value);
        var data = result.GetProperty("data").EnumerateObject()
            .Where(p => p.Name is not ("audio_base64" or "b64_json" or "url" or "image_url"))
            .ToDictionary(p => p.Name, p => p.Value);
        Set(fields, "data", data);
        if (UsageCounts(result, "credits_used") is { } usage) fields["usage"] = usage;
        return SafeResult(JsonSerializer.SerializeToElement(fields), RequiredKey(credentials, Id));
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("Suprsonic supports text-to-image only.", 422);

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Model != "images" || string.IsNullOrWhiteSpace(request.Prompt) || request.N is not (null or 1)
            || request.Stream == true || request.ResponseFormat is not (null or "b64_json"))
            throw new ProviderRequestException("Expected one non-streaming Suprsonic image prompt.", 422);
        var fields = MediaJobs.Options(Id, request.AdditionalProperties, "aspect_ratio", "aspectRatio", "image_size");
        Set(fields, "prompt", request.Prompt);
        if (fields.Remove("aspectRatio", out var ratio)) fields.TryAdd("aspect_ratio", ratio);
        if (request.Size is { Length: > 0 } size and not "auto")
        {
            if (size.Split('x') is [var w, var h] && int.TryParse(w, out var width) && int.TryParse(h, out var height) && width > 0 && height > 0)
            {
                var (a, b) = (width, height);
                while (b != 0) (a, b) = (b, a % b);
                fields.TryAdd("aspect_ratio", JsonSerializer.SerializeToElement($"{width / a}:{height / a}"));
                size = Math.Max(width, height) switch { 512 => "512px", 1024 => "1K", 2048 => "2K", 3840 or 4096 => "4K", _ => size };
            }
            fields.TryAdd("image_size", JsonSerializer.SerializeToElement(size));
        }
        if (fields.ContainsKey("image_size") && StringOption(fields, "image_size") is not ("512px" or "1K" or "2K" or "4K"))
            throw new ProviderRequestException("Expected a Suprsonic size of 512px, 1K, 2K or 4K.");
        var result = await PostAsync("images/generate", fields, ct);
        var data = result.GetProperty("data");
        var format = String(data, "content_type") switch { "image/png" => "png", "image/jpeg" => "jpeg", _ => throw new JsonException("Invalid Suprsonic image type.") };
        var image = String(data, "b64_json");
        if (string.IsNullOrWhiteSpace(image) || !System.Buffers.Text.Base64.IsValid(image)) throw new JsonException("Invalid Suprsonic image.");
        var details = Details(result);
        return ImageProviderUsage.Capture(new() { Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), OutputFormat = format, Data = [new() { B64Json = image }],
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(Metadata(Id, details)) } },
            details, new(), Property(details, "usage"));
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model) || string.IsNullOrWhiteSpace(request.Input) || request.Input.Length > 2000 || request.StreamFormat is not (null or "audio"))
            throw new ProviderRequestException("Suprsonic TTS requires 1–2000 characters and file output.");
        var fields = MediaJobs.Options(Id, request.AdditionalProperties, "voice_model", "voice", "provider", "encoding", "sample_rate");
        var voice = request.Voice ?? StringOption(fields, "voice_model") ?? StringOption(fields, "voice");
        fields.Remove("voice");
        if (voice is not null) Set(fields, "voice_model", voice);
        Set(fields, "text", request.Input);
        var encoding = (request.ResponseFormat ?? StringOption(fields, "encoding")) switch
        {
            null or "mp3" or "audio/mpeg" => "mp3", "linear16" or "pcm" or "pcm16" or "audio/pcm" => "linear16",
            _ => throw new ProviderRequestException("Suprsonic supports MP3 or linear16 only.", 422)
        };
        Set(fields, "encoding", encoding);
        if (fields.TryGetValue("sample_rate", out var rate) && (encoding != "linear16" || rate.ValueKind != JsonValueKind.Number
            || !rate.TryGetInt32(out var hz) || hz is not (8000 or 16000 or 24000))) throw new ProviderRequestException("Invalid linear16 sample rate.");
        var result = await PostAsync("speech/synthesize", fields, ct);
        var data = result.GetProperty("data");
        var mime = String(data, "format") switch { "mp3" => "audio/mpeg", "linear16" => "audio/pcm", _ => throw new JsonException("Unknown Suprsonic audio format.") };
        if (Property(data, "audio_base64") is not { ValueKind: JsonValueKind.String } audio || !audio.TryGetBytesFromBase64(out var bytes))
            throw new JsonException("Invalid Suprsonic audio.");
        return MediaJobs.Speech(Id, bytes, mime, Details(result), UsageCounts(result, "credits_used"));
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Unknown Suprsonic transcription model.");
        var fields = MediaJobs.FileOptions(Id, audio, options);
        if (!string.IsNullOrWhiteSpace(language)) Set(fields, "language", language);
        var encoded = await BoundedBase64Async(audio, 100 * 1024 * 1024, ct);
        if (encoded.Length == 0) throw new ProviderRequestException("Expected audio.");
        Set(fields, "audio_base64", encoded);
        const string path = "speech/transcribe";
        var first = await PostAsync(path, fields, ct);
        var final = await MediaJobs.PollAsync(first, state =>
        {
            var data = state.GetProperty("data");
            if (String(data, "status") is null or "done" or "completed")
            {
                if (String(data, "transcript") is null) throw new JsonException("Missing Suprsonic transcript.");
                return null;
            }
            if (String(data, "status") != "processing")
                throw new UpstreamHttpException(HttpStatusCode.BadGateway, "Suprsonic transcription did not complete.");
            if (String(data, "source_job_id") is { Length: > 0 } job) Set(fields, "source_job_id", job);
            return Property(data, "retry_after_seconds") is { ValueKind: JsonValueKind.Number } delay ? delay.GetDouble() : 2;
        }, (_, token) => PostAsync(path, fields, token), time ?? TimeProvider.System, ct);
        var details = Details(final);
        return MediaJobs.Transcript(Id, details.GetProperty("data"), details, UsageCounts(final, "credits_used"));
    }
}
