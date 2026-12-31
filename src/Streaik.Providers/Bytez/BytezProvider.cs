using System.Buffers.Binary;
using System.Buffers.Text;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class BytezRegistration
{
    public static IServiceCollection AddBytez(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, BytezProvider.Id, "https://api.bytez.com/models/v2/");
        PublicMediaDelivery.AddClient(services, BytezProvider.Assets);
        return services.AddProvider<BytezProvider>(BytezProvider.Id);
    }
}

internal sealed class BytezProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id, "openai/v1/"), INativeChatOptionsProvider,
      IImageProvider, IStreamingImagesProvider, ISpeechProvider, IVideoProvider, IEmbeddingMetadataProvider, ITranscriptionProvider
{
    internal const string Id = "bytez";
    internal const string Assets = "bytez-assets";
    private const int ImageLimit = 25 * 1024 * 1024;
    private const int AudioLimit = 25 * 1024 * 1024;
    private const int VideoLimit = 64 * 1024 * 1024;

    private static readonly HashSet<string> InferenceFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "text", "prompt", "input", "stream" };
    private static readonly HashSet<string> ImageFields = new(InferenceFields, StringComparer.OrdinalIgnoreCase)
        { "n", "size", "seed", "aspect_ratio", "aspectRatio", "files", "image", "images", "mask", "partial_images", "response_format" };
    private static readonly HashSet<string> SpeechFields = new(InferenceFields, StringComparer.OrdinalIgnoreCase)
        { "voice", "instructions", "speed", "language", "response_format", "stream_format" };
    private static readonly HashSet<string> EmbeddingFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "text", "input", "encoding_format", "user", "dimensions", "params", "normalize", "truncate" };

    private static readonly (string Task, string Type)[] Tasks =
    [
        ("chat", "language"), ("translation", "language"), ("automatic-speech-recognition", "transcription"),
        ("text-to-speech", "speech"), ("text-to-audio", "music"), ("text-to-image", "image"),
        ("text-to-video", "video"), ("feature-extraction", "embedding")
    ];
    // Providers are scoped. Never share a private catalog or task selection between credentials.
    private readonly HashSet<string> translations = new(StringComparer.Ordinal);
    internal bool IsTranslation(string model) => translations.Contains(model);

    private static Action<HttpRequestHeaders> NativeAuth(string key)
        => headers => headers.TryAddWithoutValidation("Authorization", key);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var key = ConfiguredApiKey();
        if (string.IsNullOrWhiteSpace(key)) yield break;
        using var client = CreateClient();
        async Task<JsonElement> List(string path)
        {
            var raw = await NativeHttp.GetAsync<JsonElement>(client, "list/" + path, NativeAuth(key), ct);
            if (Property(raw, "error").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
                || Property(raw, "output").ValueKind != JsonValueKind.Array)
                throw new IOException("Bytez returned an invalid discovery result.");
            return Property(raw, "output");
        }
        var available = (await List("tasks")).EnumerateArray().Where(t => t.ValueKind == JsonValueKind.String)
            .Select(t => t.GetString()).ToHashSet(StringComparer.Ordinal);
        var seen = new HashSet<(string, string)>();
        foreach (var (task, type) in Tasks)
        {
            if (!available.Contains(task)) continue;
            foreach (var item in (await List("models?task=" + task)).EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                if (String(item, "task") != task || String(item, "modelId") is not { } model || !ValidModel(model) || !seen.Add((model, type))) continue;
                if (task == "translation") translations.Add(model);
                yield return new Model { Id = model, Name = model, OwnedBy = Id, Type = type, Tags = task == "translation" ? ["translate"] : null };
            }
        }
    }

    protected override Action<HttpRequestHeaders> ChatAuth() => headers => headers.Authorization = new("Key", ApiKey());

    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranslation(request.Model)) return await base.CompleteChatAsync(request, headers, ct);
        NativeTextTask.Validate(request);
        var text = NativeTextTask.Text(request.Messages.LastOrDefault(m => m.Role == "user")?.Content
            ?? throw new ProviderRequestException("Bytez translation requires user text."));
        if (string.IsNullOrWhiteSpace(text)) throw new ProviderRequestException("Bytez translation requires nonempty text.");
        var payload = NativeMediaOptions.Read(Id, request.AdditionalProperties, InferenceFields, legacyMetadata: true);
        NativeMediaOptions.Set(payload, "text", text);
        var (raw, output) = await RunAsync(request.Model, payload, headers, ct);
        return NativeTextTask.Result(request.Model, Id, output, raw);
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (IsTranslation(request.Model)) yield return NativeTextTask.Completed(await CompleteChatAsync(request, headers, ct));
        else await foreach (var part in base.StreamChatAsync(request, headers, ct)) yield return part;
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!MediaTypeHeaderValue.TryParse(mediaType, out var parsed) || parsed.MediaType is not { } mime
            || !mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)) throw new ProviderRequestException("Bytez requires audio.");
        var data = await BoundedBase64Async(audio, AudioLimit, ct);
        return await TranscribeInputAsync(model, "base64", $"data:{mime};base64,{data}", options, headers, ct);
    }

    internal Task<TranscriptionResponse> TranscribeUrlAsync(string model, string url, IReadOnlyDictionary<string, JsonElement>? options,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        _ = PublicMediaDelivery.RequirePublicHttpsUri(url);
        return TranscribeInputAsync(model, "url", url, options, headers, ct);
    }

    private async Task<TranscriptionResponse> TranscribeInputAsync(string model, string field, string input,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        if (options?.TryGetValue("params", out var parameters) == true) payload["params"] = parameters;
        NativeMediaOptions.Set(payload, field, input);
        var (raw, output) = await RunAsync(model, payload, headers, ct);
        return new() { Text = output, ProviderMetadata = Metadata(raw) };
    }

    internal async Task<(IEnumerable<object> Audio, Dictionary<string, JsonElement> Metadata)> MusicAsync(string model, string prompt,
        Dictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (raw, output) = await InferAsync(model, prompt, NativeMediaOptions.ReadScoped(Id, options, InferenceFields), headers, ct);
        var (data, mimeType) = await DownloadAsync(output, "audio/mpeg", AudioLimit, ct);
        if (!mimeType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)) throw new IOException("Bytez returned a non-audio asset.");
        return ([new { type = "audio", data, mimeType }], Metadata(raw));
    }

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, ImageFields);
        var (raw, output) = await InferAsync(request.Model, request.Prompt, options, headers, ct);
        var (data, mime) = await DownloadAsync(output, "image/png", ImageLimit, ct);
        var warnings = new List<object>();
        if (request.N is not null) warnings.Add(Unsupported("n"));
        if (!string.IsNullOrWhiteSpace(request.Size)) warnings.Add(Unsupported("size"));
        if (request.AdditionalProperties?.ContainsKey("seed") == true) warnings.Add(Unsupported("seed"));
        if (request.AdditionalProperties?.ContainsKey("aspect_ratio") == true) warnings.Add(Unsupported("aspectRatio"));
        return new() { Created = created, Data = [new() { B64Json = data }], OutputFormat = mime == "image/svg+xml" ? "svg" : mime[6..],
            AdditionalProperties = new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(Metadata(raw), Json),
                ["warnings"] = JsonSerializer.SerializeToElement(warnings, Json) } };
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        yield return NativeMediaOptions.CompletedImage(await GenerateImageAsync(request, headers, ct), edit: false);
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("Bytez supports text-to-image generation only.", 422);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("Bytez supports text-to-image generation only.", 422);

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.StreamFormat == "sse") throw new ProviderRequestException("Bytez does not offer native speech streaming.", 422);
        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechFields);
        var (raw, output) = await InferAsync(request.Model, request.Input, options, headers, ct);
        var (data, mime) = await DownloadAsync(output, "audio/mpeg", AudioLimit, ct);
        var audio = new ByteArrayContent(Convert.FromBase64String(data));
        audio.Headers.ContentType = new(mime);
        return new SpeechProviderResponse(audio, Metadata(raw));
    }

    public async Task<OpenAIEmbeddingResponse> EmbedAsync(OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => (await EmbedWithMetadataAsync(request, headers, ct)).Result;

    public async Task<(OpenAIEmbeddingResponse Result, JsonElement Body, Dictionary<string, string?> Headers)> EmbedWithMetadataAsync(
        OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Dimensions is not null || request.User is not null)
            throw new ProviderRequestException("Bytez embeddings do not support dimensions or user.");
        var encoding = request.EncodingFormat?.ToLowerInvariant();
        if (encoding is not (null or "float" or "base64"))
            throw new ProviderRequestException("Bytez embeddings support float or base64 encoding only.");
        var inputs = request.Input.ValueKind switch
        {
            JsonValueKind.String => [request.Input.GetString()!],
            JsonValueKind.Array => request.Input.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String ? item.GetString()!
                : throw new ProviderRequestException("Bytez embeddings require string inputs.")).ToArray(),
            _ => throw new ProviderRequestException("Bytez embeddings require string inputs.")
        };
        if (inputs.Length == 0 || inputs.Any(string.IsNullOrWhiteSpace))
            throw new ProviderRequestException("Bytez embeddings require at least one non-empty input string.");
        if (!ValidModel(request.Model)) throw new ProviderRequestException("Invalid Bytez model ID.");

        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, EmbeddingFields);
        using var client = CreateClient();
        var bodies = new JsonElement[inputs.Length];
        Dictionary<string, string?> responseHeaders = [];
        var data = new OpenAIEmbeddingData[inputs.Length];
        for (var i = 0; i < inputs.Length; i++)
        {
            var payload = new Dictionary<string, JsonElement>(options, StringComparer.OrdinalIgnoreCase);
            NativeMediaOptions.Set(payload, "text", inputs[i]);
            var (body, upstream) = await NativeHttp.PostJsonAsync(client, request.Model, payload, NativeAuth(ApiKey()), headers, Json, ct);
            if (Property(body, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                throw new ProviderRequestException(String(body, "error") ?? "Bytez returned an embeddings error.");
            var vector = Property(body, "output");
            bodies[i] = body;
            responseHeaders = upstream;
            data[i] = new() { Index = i, Embedding = EmbeddingVector(vector, encoding == "base64") };
        }

        var metadataBody = bodies.Length == 1
            ? bodies[0]
            : JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["model"] = request.Model,
                ["results"] = bodies
            }, Json);
        return (new() { Model = request.Model, Data = data, Usage = new() { PromptTokens = 0, TotalTokens = 0 } },
            metadataBody, NativeHttp.SafeResponseMetadataHeaders(responseHeaders));
    }

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var warnings = new List<object>();
        if (request.Image is not null) warnings.Add(Unsupported("image"));
        if (request.Fps is not null) warnings.Add(Unsupported("fps"));
        if (request.N is not null) warnings.Add(Unsupported("n"));
        if (request.Seed is not null) warnings.Add(Unsupported("seed"));
        if (request.Duration is not null) warnings.Add(Unsupported("duration"));
        if (!string.IsNullOrWhiteSpace(request.Resolution)) warnings.Add(Unsupported("resolution"));
        if (!string.IsNullOrWhiteSpace(request.AspectRatio)) warnings.Add(Unsupported("aspectRatio"));
        if (request.GenerateAudio is not null) warnings.Add(Unsupported("generateAudio"));
        if (request.FrameImages?.Any() == true) warnings.Add(Unsupported("frameImages"));
        if (request.InputReferences?.Any() == true) warnings.Add(Unsupported("inputReferences"));

        var options = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, InferenceFields);
        var (raw, output) = await InferAsync(request.Model, request.Prompt, options, headers, ct);
        // The gateway protects this adapter-local reference before returning it to a caller.
        var operation = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new VideoAsset(output, request.Model), Json));
        return new() { Operation = operation, Warnings = warnings, ProviderMetadata = Metadata(raw),
            Response = new() { ModelId = request.Model, Timestamp = DateTime.UtcNow } };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        VideoAsset asset;
        try { asset = JsonSerializer.Deserialize<VideoAsset>(Base64Url.DecodeFromChars(operation), Json) ?? throw new JsonException(); }
        catch (Exception error) when (error is FormatException or JsonException)
        { throw new ProviderRequestException("Invalid Bytez video operation."); }
        var (data, mime) = await DownloadAsync(asset.Url, "video/mp4", VideoLimit, ct);
        return new VideoOperationCompletedResult { Videos = [new() { Type = "base64", Data = data, MediaType = mime }],
            ProviderMetadata = Metadata(new { url = asset.Url }), Response = new() { ModelId = asset.Model, Timestamp = DateTime.UtcNow } };
    }

    private async Task<(JsonElement Raw, string Output)> InferAsync(string model, string? text, Dictionary<string, JsonElement> payload,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new ProviderRequestException("Bytez requires text input.");
        payload["text"] = JsonSerializer.SerializeToElement(text);
        var result = await RunAsync(model, payload, headers, ct);
        _ = PublicMediaDelivery.RequirePublicHttpsUri(result.Output);
        return result;
    }

    private static bool ValidModel(string model) => !string.IsNullOrEmpty(model) && model.Split('/').All(segment => segment is not ("" or "." or "..")
        && segment.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'));

    private async Task<(JsonElement Raw, string Output)> RunAsync(string model, Dictionary<string, JsonElement> payload,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!ValidModel(model)) throw new ProviderRequestException("Invalid Bytez model ID.");
        using var client = CreateClient();
        var key = ApiKey();
        var (raw, _) = await NativeHttp.PostJsonAsync(client, model, payload, NativeAuth(key), headers, Json, ct);
        if (Property(raw, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            throw new IOException("Bytez reported an inference error.");
        var output = String(raw, "output") ?? throw new JsonException("Bytez did not return a string output.");
        return (NativeMediaOptions.SafeResult(raw, key), output);
    }

    private async Task<(string Data, string Mime)> DownloadAsync(string output, string defaultMime, int limit, CancellationToken ct)
    {
        var uri = PublicMediaDelivery.RequirePublicHttpsUri(output);
        var extension = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant();
        var fallback = (defaultMime, extension) switch
        {
            ("image/png", ".jpg" or ".jpeg") => "image/jpeg",
            ("image/png", ".webp" or ".gif" or ".avif" or ".bmp") => $"image/{extension[1..]}",
            ("audio/mpeg", ".wav" or ".ogg" or ".opus" or ".flac" or ".aac" or ".webm") => $"audio/{extension[1..]}",
            ("audio/mpeg", ".m4a" or ".mp4") => "audio/mp4",
            ("video/mp4", ".webm") => "video/webm",
            ("video/mp4", ".mov") => "video/quicktime",
            ("video/mp4", ".mkv") => "video/x-matroska",
            ("video/mp4", ".avi") => "video/x-msvideo",
            _ => defaultMime
        };
        using var delivery = CreateClient(Assets);
        var result = await PublicMediaDelivery.DownloadAsync(delivery, output, fallback, limit, ct);
        return result.Data.Length == 0 ? throw new IOException("Bytez returned an empty asset.") : result;
    }

    private static Dictionary<string, JsonElement> Metadata<T>(T raw) => NativeMediaOptions.Metadata(Id, raw);
    private static object Unsupported(string feature) => new { type = "unsupported", feature };
    private static JsonElement EmbeddingVector(JsonElement value, bool base64)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() == 0)
            throw new JsonException("Bytez did not return an embedding vector.");
        var bytes = base64 ? new byte[checked(value.GetArrayLength() * sizeof(float))] : null;
        var offset = 0;
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetSingle(out var number) || !float.IsFinite(number))
                throw new JsonException("Bytez returned an invalid embedding value.");
            if (bytes is not null) BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(offset, sizeof(float)), number);
            offset += sizeof(float);
        }
        return bytes is null ? value : JsonSerializer.SerializeToElement(Convert.ToBase64String(bytes));
    }
    private sealed record VideoAsset(string Url, string Model);
}
