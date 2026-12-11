using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class HeyGenProviderRegistration
{
    public static IServiceCollection AddHeyGen(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, HeyGenProvider.Id, "https://api.heygen.com/");
        PublicMediaDelivery.AddClient(services, HeyGenProvider.Assets);
        return services.AddProvider<HeyGenProvider>(HeyGenProvider.Id);
    }
}

internal sealed partial class HeyGenProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IResponsesProvider, INativeChatOptionsProvider, IVideoProvider, ISpeechProvider, IStreamingSpeechEventsProvider, IChatAudioRoutingProvider
{
    internal const string Id = "heygen";
    internal const string Assets = "heygen-assets";
    private const string VideoAgents = "v3/video-agents";
    private const string VideoModel = "video_agent";
    private const string AgentModel = VideoModel + "/chat";
    private const int MaxAssetBytes = 64 * 1024 * 1024;
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase)
    { "model", "stream", "stream_format", "authorization", "api-key", "api_key", "apiKey", "x-api-key", "headers" };

    internal static bool IsVideoModel(string model) => model == VideoModel || model.StartsWith(VideoModel + "/", StringComparison.Ordinal) && model != AgentModel;
    public bool IsSpeechModel(string model) => !IsVideoModel(model) && model != AgentModel;
    public bool IsTranscriptionModel(string model) => false;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { Length: > 0 } key || string.IsNullOrWhiteSpace(key)) yield break;
        yield return new() { Id = AgentModel, Name = "Video Agent Chat", Type = "language", OwnedBy = "HeyGen", Tags = ["agent"] };
        yield return new() { Id = VideoModel, Name = "Video Agent", Type = "video", OwnedBy = "HeyGen" };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { AgentModel, VideoModel };
        foreach (var type in new[] { "public", "private" })
            await foreach (var voice in CatalogAsync($"v3/voices?type={type}&engine=starfish&limit=100", key, ct))
            {
                if (FirstString(voice, "voice_id", "voiceId", "id") is not { Length: > 0 } id || !seen.Add(id) || !IsSpeechModel(id)) continue;
                var name = FirstString(voice, "name", "display_name", "displayName") ?? id;
                var language = FirstString(voice, "language", "locale");
                var tags = new[] { "voice", language, String(voice, "gender") }.OfType<string>().ToArray();
                yield return new() { Id = id, Name = name, Type = "speech", OwnedBy = "HeyGen", Tags = tags };
            }
        await foreach (var style in CatalogAsync(VideoAgents + "/styles?limit=100", key, ct))
            if (String(style, "style_id") is { Length: > 0 } styleId && seen.Add($"{VideoModel}/{styleId}"))
                yield return new() { Id = $"{VideoModel}/{styleId}", Name = String(style, "name") ?? styleId, Type = "video", OwnedBy = "HeyGen", Tags = ["agent"] };
    }

    private async IAsyncEnumerable<JsonElement> CatalogAsync(string path, string key, [EnumeratorCancellation] CancellationToken ct)
    {
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        string? token = null;
        for (var page = 0; page < 1000; page++)
        {
            var (root, _) = await SendAsync(HttpMethod.Get, token is null ? path : path + "&token=" + Uri.EscapeDataString(token), null, key, null, ct);
            var data = Data(root);
            var rows = data.ValueKind == JsonValueKind.Array ? data : new[] { "voices", "styles", "items", "results", "data" }
                .Select(name => Property(data, name)).FirstOrDefault(candidate => candidate.ValueKind == JsonValueKind.Array);
            foreach (var row in Array(rows)) yield return row;
            token = FirstString(data, "token", "next_token", "nextToken", "cursor") ?? FirstString(root, "token", "next_token", "nextToken", "cursor");
            if (string.IsNullOrWhiteSpace(token) || !tokens.Add(token)) yield break;
        }
    }

    public async Task<VideoOperationStartResult> StartVideoAsync(VideoRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsVideoModel(request.Model)) throw new ProviderRequestException("Select a HeyGen Video Agent generation model.", 422);
        var body = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, Controls);
        var prompt = body.TryGetValue("prompt", out var nativePrompt) ? ReadString(nativePrompt) : request.Prompt;
        if (string.IsNullOrWhiteSpace(prompt)) throw new ProviderRequestException("HeyGen video generation requires a prompt.");
        NativeMediaOptions.Set(body, "prompt", prompt.Trim());
        if (request.Model.StartsWith(VideoModel + "/", StringComparison.Ordinal) && !body.ContainsKey("style_id"))
            NativeMediaOptions.Set(body, "style_id", Uri.UnescapeDataString(request.Model[(VideoModel.Length + 1)..]));
        if (body.TryGetValue("mode", out var mode) && ReadString(mode) == "chat")
            throw new ProviderRequestException("Use heygen/video_agent/chat for conversational sessions.", 422);
        var key = RequiredKey(credentials, Id);
        var (root, responseHeaders) = await SendAsync(HttpMethod.Post, VideoAgents, body, key, headers, ct);
        var data = Data(root);
        var videoId = FirstString(data, "video_id", "videoId") ?? throw new JsonException("HeyGen returned no video ID.");
        var raw = NativeMediaOptions.SafeResult(root, key);
        return new() { Operation = videoId, Warnings = VideoWarnings(request), Response = VideoResponse(request.Model, responseHeaders, key),
            ProviderMetadata = NativeMediaOptions.Metadata(Id, new { videoId, sessionId = FirstString(data, "session_id", "sessionId"), status = String(data, "status"), raw }) };
    }

    public async Task<VideoOperationStatusResult> GetVideoAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = RequiredKey(credentials, Id);
        var (root, responseHeaders) = await SendAsync(HttpMethod.Get, $"v3/videos/{Segment(operation)}", null, key, headers, ct);
        var data = Data(root);
        var status = FirstString(data, "status") ?? String(root, "status");
        var url = FirstString(data, "video_url", "videoUrl");
        var raw = NativeMediaOptions.SafeResult(root, key, url);
        var metadata = NativeMediaOptions.Metadata(Id, new { videoId = operation, status, raw });
        var details = VideoResponse(VideoModel, responseHeaders, key);
        if (status is "pending" or "processing" or "generating" or "queued")
            return new VideoOperationPendingResult { ProviderMetadata = metadata, Response = details };
        if (status is "failed" or "cancelled" || status == "completed" && string.IsNullOrWhiteSpace(url))
            return new VideoOperationErrorResult { ProviderMetadata = metadata, Response = details,
                Error = FirstString(Data(raw), "failure_message", "failure_code") ?? $"HeyGen video generation did not return a video ({status})." };
        if (status != "completed") throw new JsonException("Unknown HeyGen video status.");
        var (base64, mime) = await DownloadAsync(url!, GuessMime(url!, "video/mp4"), ct);
        return new VideoOperationCompletedResult { ProviderMetadata = metadata, Response = details,
            Videos = [new() { Type = "base64", Data = base64, MediaType = mime }] };
    }

    private static IEnumerable<object> VideoWarnings(VideoRequest request)
    {
        if (request.N is > 1) yield return new { type = "unsupported", feature = "n" };
        if (request.Fps is not null) yield return new { type = "unsupported", feature = "fps" };
        if (request.Seed is not null) yield return new { type = "unsupported", feature = "seed" };
        if (request.Duration is not null) yield return new { type = "unsupported", feature = "duration" };
        if (!string.IsNullOrWhiteSpace(request.AspectRatio)) yield return new { type = "unsupported", feature = "aspect_ratio" };
        if (!string.IsNullOrWhiteSpace(request.Resolution)) yield return new { type = "unsupported", feature = "resolution" };
        if (request.Image is not null || request.InputReferences?.Any() == true || request.FrameImages?.Any() == true)
            yield return new { type = "unsupported", feature = "image" };
    }

    private static HeaderResponseData VideoResponse(string model, Dictionary<string, string> headers, string key)
        => new() { ModelId = model, Timestamp = DateTime.UtcNow, Headers = headers.Where(pair => !pair.Value.Contains(key, StringComparison.Ordinal))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase) };

    private async Task<(JsonElement Body, Dictionary<string, string> Headers)> SendAsync(HttpMethod method, string path, object? body, string key,
        IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add("x-api-key", key);
        if (headers is not null) NativeHttp.ApplyHeaders(request, headers);
        if (body is not null) request.Content = JsonContent.Create(body, options: Json);
        using var response = await NativeHttp.SendAsync(client, request, ct);
        var root = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var error = Property(root, "error");
        if (error.ValueKind == JsonValueKind.String ? !string.IsNullOrWhiteSpace(error.GetString())
            : error.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            throw new HttpRequestException("HeyGen rejected the operation.");
        return (root, NativeHttp.SafeResponseMetadataHeaders(response));
    }

    private async Task<(string Base64, string Mime)> DownloadAsync(string url, string fallback, CancellationToken ct)
    {
        using var assets = clients.CreateClient(Assets);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        return await PublicMediaDelivery.DownloadAsync(assets, url, fallback, MaxAssetBytes, timeout.Token);
    }

    private static string GuessMime(string url, string fallback) => Path.GetExtension(PublicMediaDelivery.RequirePublicHttpsUri(url).AbsolutePath).ToLowerInvariant() switch
    {
        ".mp3" => "audio/mpeg", ".wav" => "audio/wav", ".ogg" => "audio/ogg", ".flac" => "audio/flac", ".m4a" => "audio/mp4",
        ".mp4" => "video/mp4", ".webm" => "video/webm", ".mov" => "video/quicktime", ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp", ".pdf" => "application/pdf", _ => fallback
    };

    private static JsonElement Data(JsonElement root) => Property(root, "data") is { ValueKind: JsonValueKind.Object or JsonValueKind.Array } data ? data : root;
    private static string? ReadString(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static string? FirstString(JsonElement root, params string[] names)
        => names.Select(name => String(root, name)).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
    private static string Segment(string id) => id.Length is > 0 and <= 512 && id is not ("." or "..") && !id.Any(char.IsControl)
        ? Uri.EscapeDataString(id) : throw new ProviderRequestException("Invalid HeyGen operation or session identifier.");
}
