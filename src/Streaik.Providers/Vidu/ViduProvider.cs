using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class ViduProviderRegistration
{
    public static IServiceCollection AddVidu(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ViduProvider.Id, "https://api.vidu.com/ent/v2/");
        PublicMediaDelivery.AddClient(services, ViduProvider.Assets);
        return services.AddProvider<ViduProvider>(ViduProvider.Id);
    }
}

internal sealed partial class ViduProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IImageProvider, IStreamingImagesProvider, IVideoProvider, ISpeechProvider, IChatAudioRoutingProvider
{
    internal const string Id = "vidu";
    internal const string Assets = "vidu-assets";
    private const int InlineLimit = 25 * 1024 * 1024;
    private static readonly TimeSpan PollTimeout = TimeSpan.FromMinutes(10);

    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct) => StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct);
    public bool IsSpeechModel(string model) => model.ToLowerInvariant() is "audio1.0" or "audio-tts";
    public bool IsTranscriptionModel(string model) => false;

    private async Task<JsonElement> SendJsonAsync(HttpMethod method, string path, JsonObject? body, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        return await JsonAsync<JsonElement>(client, method, path, body is null ? null : JsonContent.Create(body),
            "Token", RequiredKey(credentials, Id), headers, ct);
    }

    private static string TaskId(string? id) => id is { Length: > 0 and <= 256 } && id != "." && id != ".."
        && id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.')
        ? id : throw new JsonException("Vidu returned an invalid task ID.");

    private Task<JsonElement> CheckTaskAsync(string operation, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SendJsonAsync(HttpMethod.Get, $"tasks/{TaskId(operation)}/creations", null, headers, ct);

    private async Task<JsonElement> RunTaskAsync(string endpoint, JsonObject body, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(PollTimeout);
        try
        {
            var started = await SendJsonAsync(HttpMethod.Post, endpoint, body, headers, deadline.Token);
            var id = TaskId(String(started, "task_id"));
            while (true)
            {
                var result = await CheckTaskAsync(id, headers, deadline.Token);
                switch (State(result))
                {
                    case "success": return result;
                    case "failed" or "cancelled" or "canceled": throw new ProviderRequestException("The Vidu task did not complete successfully.", 502);
                }
                await Task.Delay(TimeSpan.FromSeconds(2), deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new ProviderRequestException("Timed out waiting for Vidu to complete the task.", 504);
        }
    }

    private static string? State(JsonElement result) => String(result, "state")?.ToLowerInvariant();
    private static IEnumerable<string> CreationUrls(JsonElement result)
        => Array(Property(result, "creations")).Select(item => String(item, "url")).OfType<string>().Where(url => !string.IsNullOrWhiteSpace(url));
    private static string FirstCreation(JsonElement result)
        => CreationUrls(result).FirstOrDefault() ?? throw new JsonException("Vidu returned no creation URL.");

    private async Task<(string Data, string Mime)> DownloadAsync(string url, string fallback, int limit, CancellationToken ct)
    {
        using var client = clients.CreateClient(Assets); // No provider credentials are sent to asset hosts.
        var uri = PublicMediaDelivery.RequirePublicHttpsUri(url);
        fallback = (fallback.Split('/')[0], Path.GetExtension(uri.AbsolutePath).ToLowerInvariant()) switch
        {
            ("image", ".jpg" or ".jpeg") => "image/jpeg", ("image", ".webp") => "image/webp", ("image", ".gif") => "image/gif",
            ("video", ".webm") => "video/webm", ("video", ".mov") => "video/quicktime",
            ("audio", ".wav") => "audio/wav", ("audio", ".flac") => "audio/flac", ("audio", ".ogg" or ".opus") => "audio/ogg",
            ("audio", ".aac") => "audio/aac", ("audio", ".m4a") => "audio/mp4", _ => fallback
        };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(1));
        try { return await PublicMediaDelivery.DownloadAsync(client, url, fallback, limit, deadline.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        { throw new ProviderRequestException("Timed out downloading Vidu media.", 504); }
    }

    private static JsonObject Payload(Dictionary<string, JsonElement> options)
    {
        var body = new JsonObject();
        foreach (var (name, value) in options) body[name] = Copy(value);
        return body;
    }

    private static void Set(JsonObject body, string name, JsonNode? value)
    {
        foreach (var alias in body.Select(pair => pair.Key).Where(key => key.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray())
            body.Remove(alias);
        body[name] = value;
    }

    private static string InputReference(string? value, string family)
        => value is { Length: > 0 } && (value.StartsWith($"data:{family}/", StringComparison.OrdinalIgnoreCase)
            || Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0)
            ? value : throw new ProviderRequestException($"Vidu requires a {family} data URL or HTTP(S) reference.", 422);

    private static object Unsupported(string feature) => new { type = "unsupported", feature };
    private static HeaderResponseData ResponseInfo(string model) => new() { ModelId = model, Timestamp = DateTime.UtcNow };
}
