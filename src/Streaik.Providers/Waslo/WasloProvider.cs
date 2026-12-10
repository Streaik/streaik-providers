using System.Buffers.Text;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Waslo;

/// <summary>Optional host policy for deriving a stable Waslo identity from trusted Vercel chat context.</summary>
public interface IWasloEndUserIdResolver
{
    /// <summary>Return a trusted stable ID, or null to require the caller's explicit Waslo userId.</summary>
    string? Resolve(ChatRequest request, ClaimsPrincipal principal);
}

public static class WasloRegistration
{
    public static IServiceCollection AddWaslo(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, WasloProvider.Id, "https://api.waslo.io/v1/");
        PublicMediaDelivery.AddClient(services, WasloProvider.Assets);
        return services.AddProvider<WasloProvider>(WasloProvider.Id, "Idempotency-Key");
    }
}

internal sealed partial class WasloProvider(IHttpClientFactory clients, IProviderCredentials credentials) : IModelListingProvider
{
    internal const string Id = "waslo";
    internal const string Assets = "waslo-assets";
    private const string ReplyModel = "reply";
    private const int MaxMediaBytes = 10 * 1024 * 1024;
    private const int MaxReplyMediaBytes = 20 * 1024 * 1024;
    private const int MaxReplyAssets = 12;
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "stream", "input", "messages", "store", "background", "previous_response_id", "conversation" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await Task.CompletedTask;
        if (!string.IsNullOrWhiteSpace(credentials.GetApiKey(Id)))
            yield return new() { Id = ReplyModel, Name = "Waslo Agent Reply", OwnedBy = "Waslo", Type = "language", Tags = ["agent"],
                Description = "Stateful reply with one inline image, audio, video or PDF attachment and optional voice output." };
    }

    private async Task<Reply> ReplyAsync(string? model, IReadOnlyDictionary<string, JsonElement>? options, JsonElement content,
        string? instructions, string? trustedUser, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!string.Equals(model, ReplyModel, StringComparison.OrdinalIgnoreCase))
            throw new ProviderRequestException("Select waslo/reply.");
        var key = RequiredKey(credentials, Id);
        var body = NativeMediaOptions.ReadScoped(Id, options, Controls);
        var (message, attachment) = ReadContent(content);
        if (!string.IsNullOrWhiteSpace(message)) NativeMediaOptions.Set(body, "message", message);
        if (!string.IsNullOrWhiteSpace(trustedUser)) NativeMediaOptions.Set(body, "userId", trustedUser);
        if (!body.ContainsKey("systemPrompt") && !string.IsNullOrWhiteSpace(instructions)) NativeMediaOptions.Set(body, "systemPrompt", instructions);
        if (attachment is not null)
        {
            if (body.ContainsKey("media")) throw new ProviderRequestException("Supply Waslo media as either an attachment or a native option, not both.");
            NativeMediaOptions.Set(body, "media", new[] { attachment });
        }
        ValidateBody(body);

        var idempotency = headers.FirstOrDefault(header => header.Key.Equals("Idempotency-Key", StringComparison.OrdinalIgnoreCase)).Value;
        if (idempotency is { Length: > 256 } || idempotency?.Any(char.IsControl) == true)
            throw new ProviderRequestException("Invalid Waslo Idempotency-Key.");

        using var client = clients.CreateClient(Id);
        using var request = new HttpRequestMessage(HttpMethod.Post, "agent/reply") { Content = JsonContent.Create(body, options: Json) };
        request.Headers.Authorization = new("Bearer", key);
        if (!string.IsNullOrWhiteSpace(idempotency)) request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotency);
        // This POST advances Waslo's conversation. Never repeat it to produce a stream or to recover an asset.
        using var response = await NativeHttp.SendAsync(client, request, ct);
        await response.Content.LoadIntoBufferAsync(4 * 1024 * 1024, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        if (raw.ValueKind != JsonValueKind.Object) throw new JsonException("Invalid Waslo reply.");
        if (Property(raw, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            throw new IOException("Waslo returned an error in the reply.");

        var urls = Array(Property(raw, "products")).Select(product => (Url: String(product, "imageUrl"), Mime: "image/jpeg"))
            .Prepend((Url: String(raw, "audioUrl"), Mime: "audio/mpeg")).Where(asset => !string.IsNullOrWhiteSpace(asset.Url)).Distinct().ToArray();
        var metadata = NativeMediaOptions.SafeMediaResult(raw, key, urls.Select(asset => asset.Url!));
        var (files, warnings) = await LoadAssetsAsync(urls, ct);
        if (warnings != 0)
        {
            var augmented = (System.Text.Json.Nodes.JsonObject)Copy(metadata)!;
            augmented["gateway_omitted_assets"] = warnings;
            metadata = JsonSerializer.SerializeToElement(augmented, Json);
        }
        return new(Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow.ToUnixTimeSeconds(), String(metadata, "reply") ?? "", metadata, files);
    }

    private async Task<(List<Asset> Files, int Omitted)> LoadAssetsAsync((string? Url, string Mime)[] urls, CancellationToken ct)
    {
        var files = new List<Asset>();
        if (urls.Length == 0) return (files, 0);
        using var client = clients.CreateClient(Assets);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var remaining = MaxReplyMediaBytes;
        foreach (var (url, mime) in urls.Take(MaxReplyAssets))
        {
            ct.ThrowIfCancellationRequested();
            if (remaining <= 0 || deadline.IsCancellationRequested) break;
            try
            {
                var (data, contentType) = await PublicMediaDelivery.DownloadAsync(client, url!, mime, Math.Min(remaining, MaxMediaBytes), deadline.Token);
                if (!Base64.IsValid(data, out var count) || count == 0) continue;
                remaining -= count;
                files.Add(new(data, contentType));
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or IOException or JsonException or ProviderRequestException or OperationCanceledException)
            {
                // An unavailable asset must not erase a successful, state-changing reply.
            }
        }
        ct.ThrowIfCancellationRequested();
        return (files, urls.Length - files.Count);
    }

    private static void ValidateBody(Dictionary<string, JsonElement> body)
    {
        var message = body.GetValueOrDefault("message");
        if (message.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(message.GetString()) || message.GetString()!.Length > 4000)
            throw new ProviderRequestException("Waslo requires a message of 1–4000 characters.");
        var userId = body.GetValueOrDefault("userId");
        if (userId.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(userId.GetString()))
            throw new ProviderRequestException("Waslo requires a stable userId in waslo provider options.");
        foreach (var name in new[] { "userName", "systemPrompt" })
            if (body.TryGetValue(name, out var value) && value.ValueKind != JsonValueKind.String)
                throw new ProviderRequestException($"Waslo {name} must be a string.");
        if (body.TryGetValue("promptMode", out var mode) && (mode.ValueKind != JsonValueKind.String || mode.GetString() is not ("append" or "replace")))
            throw new ProviderRequestException("Waslo promptMode must be append or replace.");
        if (body.TryGetValue("responseFormat", out var format) && (format.ValueKind != JsonValueKind.String || format.GetString() is not ("text" or "voice")))
            throw new ProviderRequestException("Waslo responseFormat must be text or voice.");
        if (body.TryGetValue("classify", out var classify) && classify.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new ProviderRequestException("Waslo classify must be a boolean.");
        if (body.TryGetValue("tools", out var tools) && (tools.ValueKind != JsonValueKind.Array ||
            Array(tools).Any(tool => tool.ValueKind != JsonValueKind.String || tool.GetString() is not ("catalog" or "calendar"))))
            throw new ProviderRequestException("Waslo tools must be catalog or calendar.");
        if (!body.TryGetValue("media", out var media)) return;
        if (media.ValueKind != JsonValueKind.Array || media.GetArrayLength() != 1 || media[0].ValueKind != JsonValueKind.Object
            || String(media[0], "type") != MediaKind(String(media[0], "mimeType")) || media[0].TryGetProperty("url", out _))
            throw new ProviderRequestException("Waslo media must contain one inline item with matching type and mimeType.");
        ValidateBase64(String(media[0], "base64"));
    }

    private static (string? Text, object? Attachment) ReadContent(JsonElement content)
    {
        if (content.ValueKind == JsonValueKind.String) return (content.GetString(), null);
        if (content.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return (null, null);
        if (content.ValueKind != JsonValueKind.Array) throw new ProviderRequestException("Invalid Waslo user content.");
        var text = new List<string>();
        object? attachment = null;
        foreach (var part in Array(content))
        {
            var type = String(part, "type");
            if (type is "text" or "input_text")
            {
                if (String(part, "text") is { Length: > 0 } value) text.Add(value);
                continue;
            }
            if (attachment is not null) throw new ProviderRequestException("Waslo accepts one attachment per turn.");
            var source = Property(part, "source");
            attachment = type switch
            {
                "image" or "document" when String(source, "type") == "base64" => Inline(String(source, "data"), String(source, "media_type")),
                "image_url" => Inline(String(Property(part, "image_url"), "url")),
                "input_image" => Inline(String(part, "image_url")),
                "input_file" => Inline(String(part, "file_data"), String(part, "media_type")),
                "file" => Inline(String(Property(part, "file"), "file_data"), String(part, "media_type")),
                "input_audio" => Inline(String(Property(part, "input_audio"), "data"), String(Property(part, "input_audio"), "format") switch
                    { "mp3" => "audio/mpeg", "wav" => "audio/wav", _ => null }),
                _ => throw new ProviderRequestException("Waslo accepts text and one inline image, audio, video, or PDF.", 422)
            };
        }
        return (string.Join('\n', text), attachment);
    }

    private static object Inline(string? data, string? mime = null)
    {
        if (data?.StartsWith("data:", StringComparison.OrdinalIgnoreCase) == true)
        {
            var comma = data.IndexOf(',');
            if (comma is <= 12 or > 160 || !data.AsSpan(0, comma).EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
                throw new ProviderRequestException("Waslo requires a base64 data URL.");
            var embedded = data[5..(comma - 7)];
            if (mime is not null && !mime.Equals(embedded, StringComparison.OrdinalIgnoreCase))
                throw new ProviderRequestException("Waslo attachment MIME type does not match its data URL.");
            mime = embedded;
            data = data[(comma + 1)..];
        }
        var type = MediaKind(mime);
        ValidateBase64(data);
        return new { type, base64 = data, mimeType = mime };
    }

    private static string MediaKind(string? mime)
    {
        if (MediaTypeHeaderValue.TryParse(mime, out var parsed) && parsed.MediaType is { } type && !type.Contains('*'))
        {
            if (type.Equals("application/pdf", StringComparison.OrdinalIgnoreCase)) return "pdf";
            var kind = type.Split('/')[0].ToLowerInvariant();
            if (kind is "image" or "audio" or "video") return kind;
        }
        throw new ProviderRequestException("Waslo supports inline images, audio, video, and PDF only.", 422);
    }

    private static void ValidateBase64(string? data)
    {
        if (data is null || data.Length > ((MaxMediaBytes + 2) / 3) * 4 + 4
            || !Base64.IsValid(data, out var decoded) || decoded is <= 0 or > MaxMediaBytes)
            throw new ProviderRequestException("Waslo media requires valid nonempty base64 up to 10 MB.");
    }

    private sealed record Reply(string Id, long Created, string Text, JsonElement Native, List<Asset> Assets)
    {
        internal Dictionary<string, JsonElement> Metadata => NativeMediaOptions.Metadata(WasloProvider.Id, Native);
    }

    private sealed record Asset(string Data, string Mime)
    {
        internal string DataUrl => $"data:{Mime};base64,{Data}";
        internal string Filename => Mime switch { "audio/mpeg" => "voice.mp3", "audio/wav" => "voice.wav",
            "image/png" => "product.png", "image/jpeg" => "product.jpg", "image/webp" => "product.webp", _ => "waslo-asset" };
    }
}
