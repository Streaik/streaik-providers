using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.Renderful;

public static class RenderfulRegistration
{
    public static IServiceCollection AddRenderful(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, RenderfulProvider.Id, "https://api.renderful.ai/api/v1/");
        PublicMediaDelivery.AddClient(services, RenderfulProvider.Assets);
        return services.AddProvider<RenderfulProvider>(RenderfulProvider.Id);
    }
}

internal sealed class RenderfulProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IImageProvider, IStreamingImagesProvider, IStreamingSpeechProvider, IVideoProvider
{
    internal const string Id = "renderful";
    internal const string Assets = Id + "-assets";
    private const string Generations = "generations";
    private const int MediaLimit = 24 * 1024 * 1024;
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase)
    { "model", "prompt", "input", "response_format", "stream", "stream_format", "partial_images" };

    // The legacy chat route uses Chat Completions JSON/SSE at the same path as queued media.
    protected override string ChatEndpointPath => Generations;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { Length: > 0 } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = CreateClient();
        var body = await NativeHttp.GetAsync<JsonElement>(client, "models", Bearer(key), ct);
        var models = Property(body, "models");
        if (models.ValueKind != JsonValueKind.Array) throw new JsonException("Renderful model discovery is missing its models array.");
        foreach (var item in Array(models))
        {
            if (String(item, "id") is not { Length: > 0 } model) continue;
            var type = String(item, "type")?.Trim().ToLowerInvariant() switch
            {
                "text-to-text" => "language",
                "text-to-image" or "image-to-image" or "upscale" or "face-swap" => "image",
                "text-to-video" or "image-to-video" or "video-to-video" or "reference-to-video" or "subject-to-video" or "lip-sync" => "video",
                "text-to-audio" or "text-to-music" or "audio-to-audio" => "speech",
                _ => null // Legacy STT is not implemented; do not advertise it as runnable.
            };
            if (type is not null) yield return new() { Id = model, Name = String(item, "name") ?? model,
                Description = String(item, "description"), OwnedBy = String(item, "provider") ?? Id, Type = type };
        }
    }

    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var result = await base.CompleteChatAsync(request, headers, ct);
        result.AdditionalProperties = ChatMetadata(result.AdditionalProperties);
        return result;
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var part in base.StreamChatAsync(request, headers, ct))
        {
            part.AdditionalProperties = ChatMetadata(part.AdditionalProperties);
            yield return part;
        }
    }

    private Dictionary<string, JsonElement>? ChatMetadata(Dictionary<string, JsonElement>? extensions)
    {
        if (extensions is not { Count: > 0 }) return extensions;
        var safe = SafeResult(AgentWireMetadata.Safe(JsonSerializer.SerializeToElement(extensions, Json)), ApiKey());
        var result = safe.EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);
        // Keep compatible extensions and provide the scoped copy expected by the protocol bridges.
        var scoped = Property(safe, "providerMetadata");
        var metadata = scoped.ValueKind == JsonValueKind.Object ? scoped.EnumerateObject().ToDictionary(p => p.Name, p => p.Value) : new();
        if (!metadata.ContainsKey(Id))
            metadata[Id] = JsonSerializer.SerializeToElement(result.Where(p => p.Key != "providerMetadata").ToDictionary(), Json);
        result["providerMetadata"] = JsonSerializer.SerializeToElement(metadata, Json);
        return result;
    }

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = Payload(Read(Id, request.AdditionalProperties, Controls), request.Model, request.Prompt, "text-to-image");
        Default(payload, "n", request.N);
        Default(payload, "size", request.Size);
        var job = await RunAsync(payload, headers, ct);
        var outputs = Outputs(job);
        var result = new OpenAIImagesResponse { Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Data = [],
            AdditionalProperties = NativeTextTask.Metadata(Id, SafeJob(job, outputs)) };
        using var delivery = CreateClient(Assets);
        var remaining = MediaLimit;
        foreach (var url in outputs)
        {
            var (data, mime) = await DownloadAsync(delivery, url, "image/png", remaining, ct);
            remaining -= DecodedSize(data);
            result.OutputFormat ??= mime[6..];
            result.Data.Add(new() { B64Json = data });
        }
        if (result.Data.Count == 0) throw new JsonException("Renderful completed without images.");
        return result;
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("Renderful image references require model-specific native fields on the generation route.", 422);

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await GenerateImageAsync(request, headers, ct);
        foreach (var image in result.Data!) yield return CompletedImage(result, edit: false, image.B64Json!);
    }

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("Renderful image edits are not supported.", 422);

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = Payload(Read(Id, request.AdditionalProperties, Controls), request.Model, request.Input, "text-to-audio");
        Default(payload, "voice_id", request.Voice);
        Default(payload, "audio_format", request.ResponseFormat);
        Default(payload, "speed", request.Speed);
        var job = await RunAsync(payload, headers, ct);
        var outputs = Outputs(job);
        var url = outputs.FirstOrDefault() ?? throw new JsonException("Renderful completed without audio.");
        using var delivery = CreateClient(Assets);
        var (data, mime) = await DownloadAsync(delivery, url, "audio/mpeg", MediaLimit, ct);
        var audio = new ByteArrayContent(Convert.FromBase64String(data));
        audio.Headers.ContentType = new(mime);
        return new SpeechProviderResponse(audio, Metadata(Id, SafeJob(job, outputs)));
    }

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = Payload(ReadScoped(Id, request.ProviderOptions, Controls), request.Model, request.Prompt, "text-to-video");
        Set(payload, "type", "text-to-video");
        if (request.Resolution is { } resolution) Set(payload, "resolution", resolution);
        if (request.AspectRatio is { } ratio) Set(payload, "aspect_ratio", ratio);
        if (request.Duration is { } duration) Set(payload, "duration", duration);
        if (request.Seed is { } seed) Set(payload, "seed", seed);
        List<object> warnings = [];
        if (request.Image is not null || request.InputReferences?.Any() == true || request.FrameImages?.Any() == true)
            warnings.Add(new { type = "unsupported", feature = "mediaInputs", details = "Supply model-specific media fields through providerOptions.renderful." });
        if (request.N is not null) warnings.Add(new { type = "unsupported", feature = "n" });
        if (request.Fps is not null) warnings.Add(new { type = "unsupported", feature = "fps" });
        var (job, upstream) = await SubmitAsync(payload, headers, ct);
        return new() { Operation = JobId(job), Warnings = warnings, ProviderMetadata = Metadata(Id, SafeJob(job, Outputs(job))),
            Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow,
                Headers = NativeHttp.SafeResponseMetadataHeaders(upstream).Where(p => p.Value is not null).ToDictionary(p => p.Key, p => p.Value!) } };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (job, upstream) = await ReadJobAsync(operation, headers, ct);
        var outputs = Outputs(job);
        var status = Status(job);
        VideoOperationStatusResult result;
        if (status == "completed" && outputs.Length != 0)
        {
            List<VideoOperationVideoData> videos = [];
            using var delivery = CreateClient(Assets);
            var remaining = MediaLimit;
            foreach (var url in outputs)
            {
                var (data, mime) = await DownloadAsync(delivery, url, "video/mp4", remaining, ct);
                remaining -= DecodedSize(data);
                videos.Add(new() { Type = "base64", Data = data, MediaType = mime });
            }
            result = new VideoOperationCompletedResult { Videos = videos };
        }
        else if (status == "completed") result = new VideoOperationErrorResult { Error = "Renderful completed without video." };
        else if (Failed(status)) result = new VideoOperationErrorResult { Error = JobError(job) };
        else result = new VideoOperationPendingResult();
        result.ProviderMetadata = Metadata(Id, SafeJob(job, outputs));
        result.Response = new() { ModelId = String(job, "model") ?? Id, Timestamp = DateTime.UtcNow, Headers = upstream };
        return result;
    }

    private async Task<(JsonElement Body, Dictionary<string, string?> Headers)> SubmitAsync(Dictionary<string, JsonElement> payload,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.PostJsonAsync(client, Generations, payload, ChatAuth(), headers, Json, ct);
    }

    private async Task<(JsonElement Body, Dictionary<string, string> Headers)> ReadJobAsync(string id, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!ValidId(id)) throw new ProviderRequestException("Invalid Renderful generation ID.");
        using var client = CreateClient();
        using var response = await SendAsync(client, HttpMethod.Get, $"{Generations}/{Uri.EscapeDataString(id)}", null, "Bearer", ApiKey(), headers, ct);
        return (await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), NativeHttp.SafeResponseMetadataHeaders(response));
    }

    private async Task<JsonElement> RunAsync(Dictionary<string, JsonElement> payload, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        var token = deadline.Token;
        var (job, _) = await SubmitAsync(payload, headers, token);
        var id = JobId(job);
        while (true)
        {
            var status = Status(job);
            if (status == "completed") return job;
            if (Failed(status)) throw new HttpRequestException(JobError(job));
            (job, _) = await ReadJobAsync(id, headers, token);
            if (Status(job) != "completed" && !Failed(Status(job))) await Task.Delay(TimeSpan.FromSeconds(2), token);
        }
    }

    private static Dictionary<string, JsonElement> Payload(Dictionary<string, JsonElement> payload, string model, string prompt, string type)
    {
        if (string.IsNullOrWhiteSpace(prompt)) throw new ProviderRequestException("Renderful requires a prompt.");
        Set(payload, "model", model);
        Set(payload, "prompt", prompt);
        Default(payload, "type", type);
        return payload;
    }

    private static void Default<T>(Dictionary<string, JsonElement> payload, string name, T? value)
    {
        if (value is not null && !payload.Keys.Contains(name, StringComparer.OrdinalIgnoreCase)) Set(payload, name, value);
    }

    private static bool ValidId(string? id) => id is { Length: > 0 and <= 256 } && id is not ("." or "..")
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
    private static string JobId(JsonElement job) => String(job, "id") is { } id && ValidId(id) ? id : throw new JsonException("Renderful returned an invalid generation ID.");
    private static string? Status(JsonElement job) => String(job, "status")?.ToLowerInvariant();
    private static bool Failed(string? status) => status is "failed" or "cancelled" or "canceled";
    private string JobError(JsonElement job) => ProviderErrorText.Sanitize(String(job, "error") ?? String(job, "message"), [ApiKey()]) ?? "Renderful generation failed.";
    private static string[] Outputs(JsonElement job) => Array(Property(job, "outputs")).Where(item => item.ValueKind == JsonValueKind.String)
        .Select(item => item.GetString()).Append(String(job, "output")).OfType<string>().Where(url => !string.IsNullOrWhiteSpace(url))
        .Distinct(StringComparer.Ordinal).Take(11).ToArray() is { Length: <= 10 } urls ? urls : throw new JsonException("Renderful returned too many media outputs.");
    private JsonElement SafeJob(JsonElement job, string[] outputs) => SafeMediaResult(AgentWireMetadata.Safe(job), ApiKey(), outputs);
    private static int DecodedSize(string data) => data.Length / 4 * 3 - (data.EndsWith("==", StringComparison.Ordinal) ? 2 : data.EndsWith('=') ? 1 : 0);

    private static async Task<(string Data, string Mime)> DownloadAsync(HttpClient delivery, string url, string fallback, int remaining, CancellationToken ct)
    {
        var uri = PublicMediaDelivery.RequirePublicHttpsUri(url);
        if (fallback == "video/mp4" && uri.AbsolutePath.EndsWith(".webm", StringComparison.OrdinalIgnoreCase)) fallback = "video/webm";
        var (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, url, fallback, remaining, ct);
        if (!mime.StartsWith(fallback[..(fallback.IndexOf('/') + 1)], StringComparison.OrdinalIgnoreCase))
            throw new JsonException("Renderful returned an unexpected media type.");
        return (data, mime);
    }
}
