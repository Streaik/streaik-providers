using System.Buffers.Text;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.InferenceClub;

public static class InferenceClubRegistration
{
    public static IServiceCollection AddInferenceClub(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, InferenceClubProvider.Id, (_, client) =>
        {
            client.BaseAddress = new("https://api.inference.club/v1/");
            client.Timeout = TimeSpan.FromMinutes(6);
        });
        PublicMediaDelivery.AddClient(services, InferenceClubProvider.Assets);
        return services.AddProvider<InferenceClubProvider>(InferenceClubProvider.Id);
    }
}

internal sealed partial class InferenceClubProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IImageProvider, IStreamingImagesProvider,
        IStreamingSpeechProvider, ITranscriptionProvider, INativeAudioTranscriptionProvider, IVideoProvider
{
    internal const string Id = "inferenceclub", Assets = Id + "-assets";
    private const int ImageLimit = 20 * 1024 * 1024, AudioLimit = 25 * 1024 * 1024;
    private CatalogEntry[]? catalog;

    public bool UsesScopedChatOptions => true;
    protected override bool AcceptChatOptionEnvelopes => true;

    public override IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        request.StreamOptions ??= new();
        request.StreamOptions.IncludeUsage ??= true;
        return base.StreamChatAsync(request, headers, ct);
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        foreach (var entry in await CatalogAsync(ct)) yield return entry.Model;
    }

    private async Task<CatalogEntry[]> CatalogAsync(CancellationToken ct)
    {
        if (catalog is not null) return catalog;
        var root = await FetchModelsAsync(ApiKey(), ct);
        if (Property(root, "data") is not { ValueKind: JsonValueKind.Array } rows)
            throw new JsonException("Missing InferenceClub model catalog.");
        var entries = new List<CatalogEntry>();
        var seen = new HashSet<(string, string)>();
        foreach (var row in rows.EnumerateArray())
        {
            var service = String(row, "service_type");
            var type = service switch
            {
                "llm" => "language", "image" => "image", "stt" => "transcription",
                "tts" or "music" => "speech", "video" => "video", _ => null
            };
            var id = String(row, "id");
            if (type is null || string.IsNullOrWhiteSpace(id) || Property(row, "active").ValueKind == JsonValueKind.False || !seen.Add((id, type))) continue;
            var clone = Array(Property(row, "supported_features")).Any(value => value.ValueKind == JsonValueKind.String && value.GetString() == "voice-cloning");
            entries.Add(new(new() { Id = id, Type = type, Name = String(row, "name") ?? id, OwnedBy = String(row, "owned_by") ?? Id,
                ContextWindow = ReadContextWindow(row), Description = String(row, "description"), Created = ProviderModelJson.ReadCreated(row) },
                service == "music" ? "music/generations" : clone ? "voice/generations" : "audio/speech"));
        }
        return catalog = entries.ToArray();
    }

    private sealed record CatalogEntry(Model Model, string SpeechPath);

    private static void SetIfPresent<T>(Dictionary<string, JsonElement> body, string field, T value)
    {
        if (value is not null) Set(body, field, value);
    }

    private static Dictionary<string, JsonElement> MediaPayload<T>(T request, IReadOnlyDictionary<string, JsonElement>? options,
        params string[] controls)
    {
        var excluded = new HashSet<string>(controls, StringComparer.OrdinalIgnoreCase);
        var body = Read(Id, options, excluded, legacyMetadata: true);
        var typed = Json.GetTypeInfo(typeof(T)).Properties.Where(property => !property.IsExtensionData).Select(property => property.Name)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var field in JsonSerializer.SerializeToElement(request, Json).EnumerateObject())
            if (typed.Contains(field.Name) && !excluded.Contains(field.Name)) Set(body, field.Name, field.Value);
        return body;
    }

    private static async Task<T> MediaDeadlineAsync<T>(Func<CancellationToken, Task<T>> run, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(6));
        try { return await run(deadline.Token); }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        { throw new ProviderRequestException("InferenceClub media request timed out.", 504); }
    }

    private static async Task<JsonElement> MediaJsonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await response.Content.LoadIntoBufferAsync((ImageLimit + 2L) / 3 * 4 + 1024 * 1024, ct);
        return await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
    }

    private static async Task<JsonElement> SendMediaJsonAsync(HttpClient client, HttpMethod method, string path, HttpContent? content,
        string key, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var response = await SendAsync(client, method, path, content, "Bearer", key, headers, ct);
        return await MediaJsonAsync(response, ct);
    }

    private static HttpContent JsonBody(Dictionary<string, JsonElement> value) => JsonContent.Create(value, options: Json);

    private static string JobId(JsonElement body)
    {
        var id = Property(body, "id");
        var value = id.ValueKind == JsonValueKind.Number ? id.GetRawText() : String(body, "id");
        return NativeVideoMedia.ValidId(value) ? value! : throw new JsonException("InferenceClub returned an invalid job ID.");
    }

    private static async Task<JsonElement> GetJobAsync(HttpClient client, string id, string key,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var result = await SendMediaJsonAsync(client, HttpMethod.Get, "jobs/" + Uri.EscapeDataString(id), null, key, headers, ct);
        if (Property(result, "id").ValueKind != JsonValueKind.Undefined && JobId(result) != id)
            throw new JsonException("InferenceClub returned a different job.");
        return result;
    }

    private static async Task<JsonElement> WaitForResultAsync(HttpClient client, JsonElement result, string key,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (String(result, "object") != "inference.job") return result;
        var id = JobId(result);
        var delay = TimeSpan.FromSeconds(3);
        while (true)
        {
            switch (String(result, "status"))
            {
                case "PROCESSED": return result;
                case "FAILED" or "CANCELED": throw new ProviderRequestException(JobFailure(result, key), 502);
                case "QUEUED" or "PROCESSING" or null: break;
                default: throw new JsonException("InferenceClub returned an unexpected job status.");
            }
            result = await GetJobAsync(client, id, key, headers, ct);
            if (String(result, "status") is "QUEUED" or "PROCESSING")
            {
                await Task.Delay(delay, ct);
                delay = TimeSpan.FromSeconds(Math.Min(15, delay.TotalSeconds * 1.5));
            }
            else if (String(result, "status") is null) throw new JsonException("InferenceClub job did not return a status.");
        }
    }

    private static string JobFailure(JsonElement job, string key)
        => NativeVideoMedia.Failure(job, key, "InferenceClub media job did not complete.");

    private static IEnumerable<JsonElement> Outputs(JsonElement result)
        => Property(result, "media") is { ValueKind: JsonValueKind.Array } media ? media.EnumerateArray()
            : Property(result, "data") is { ValueKind: JsonValueKind.Array } data ? data.EnumerateArray()
            : throw new JsonException("InferenceClub did not return a media array.");

    private async Task<(string Data, string Mime)> DownloadAsync(string url, string fallback, int limit, string? outputKey, CancellationToken ct)
    {
        var uri = PublicMediaDelivery.RequirePublicHttpsUri(url);
        using var client = CreateClient(Assets);
        // Only provider-supplied output may use the owner-gated asset route. Never authenticate client input URLs.
        if (outputKey is null || !IsPrivateAsset(uri))
            return await PublicMediaDelivery.DownloadAsync(client, url, fallback, limit, ct);

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Authorization = new("Bearer", outputKey);
        using var response = await NativeHttp.SendAsync(client, request, ct);
        var mime = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
        if (mime is null or "application/octet-stream") mime = fallback;
        if (!mime.StartsWith(fallback[..(fallback.IndexOf('/') + 1)], StringComparison.Ordinal)) throw new JsonException("Unexpected InferenceClub media type.");
        if (response.Content.Headers.ContentLength > limit) throw new ProviderRequestException("InferenceClub output exceeds the inline size limit.", 413);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        return (await BoundedBase64Async(stream, limit, ct), mime);
    }

    private static bool IsPrivateAsset(Uri uri) => uri.IdnHost == "api.inference.club"
        && uri.AbsolutePath.StartsWith("/api/inference/assets/", StringComparison.Ordinal);

    private async Task<(string Data, string Mime)> ImageInputAsync(string? value, string? mime, int remaining, CancellationToken ct)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            return await DownloadAsync(value!, mime ?? "image/png", remaining, null, ct);
        if (value?.StartsWith("data:", StringComparison.OrdinalIgnoreCase) == true)
        {
            var comma = value.IndexOf(',');
            if (comma is < 12 or > 100 || !value.AsSpan(0, comma).EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
                throw new ProviderRequestException("Invalid InferenceClub image data URL.");
            mime ??= value[5..(comma - 7)];
            value = value[(comma + 1)..];
        }
        mime ??= "image/png";
        if (!mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase) || mime[6..].Length == 0
            || !mime[6..].All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '+' or '-' or '.'))
            throw new ProviderRequestException("InferenceClub requires an image MIME type.", 415);
        if (!Base64.IsValid(value, out var bytes) || bytes == 0) throw new ProviderRequestException("InferenceClub requires a valid inline image or HTTPS image URL.");
        if (bytes > remaining) throw new ProviderRequestException("InferenceClub images exceed the input size limit.", 413);
        return (value!, mime.ToLowerInvariant());
    }
}
