using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal static class NativeVideoMedia
{
    internal const int InlineLimit = 64 * 1024 * 1024;
    internal static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase) { "model", "stream", "n", "inputReferences", "frameImages" };

    // A native value (including null) is authoritative over a derived compatibility default.
    internal static void Default<T>(Dictionary<string, JsonElement> body, string field, T value)
        => body.TryAdd(field, JsonSerializer.SerializeToElement(value, Json));

    internal static bool ValidId(string? value) => value is { Length: > 0 and <= 256 } && value is not ("." or "..")
        && value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-');

    internal static string? Family(VideoFile? file)
    {
        if (file?.MediaType is { Length: > 0 } mime) return mime.Split('/')[0].ToLowerInvariant();
        var value = file is VideoFileUrl url ? url.Url : file?.Data;
        if (value?.StartsWith("data:", StringComparison.OrdinalIgnoreCase) == true && value.IndexOf('/') is > 5 and var slash)
            return value[5..slash].ToLowerInvariant();
        if (!WebUrl(value, out var uri)) return null;
        return Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() switch
        {
            ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" => "image",
            ".mp4" or ".webm" or ".mov" or ".m4v" => "video",
            ".mp3" or ".wav" or ".ogg" or ".m4a" or ".aac" or ".flac" => "audio",
            _ => null
        };
    }

    internal static string Input(VideoFile? file, string family, bool allowInline)
    {
        var value = file is VideoFileUrl url ? url.Url : file?.Data;
        if (WebUrl(value, out _)) return value!;
        if (allowInline && value is { Length: > 0 } && file is not VideoFileUrl)
        {
            if (value.StartsWith($"data:{family}/", StringComparison.OrdinalIgnoreCase)) return value;
            if (file?.MediaType is { } mime && mime.StartsWith(family + "/", StringComparison.OrdinalIgnoreCase)
                && mime.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '/' or '.' or '+' or '-') && !value.Contains(':'))
                return $"data:{mime};base64,{value}";
        }
        throw new ProviderRequestException($"Expected a hosted {family} URL{(allowInline ? $" or inline {family} data" : "")}.", 422);
    }

    private static bool WebUrl(string? value, out Uri uri)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out var parsed) && parsed.Scheme is "https" or "http" && parsed.UserInfo.Length == 0)
        {
            uri = parsed;
            return true;
        }
        uri = null!;
        return false;
    }

    internal static async Task<VideoOperationCompletedResult> DownloadAsync(HttpClient client, string url, string? format, CancellationToken ct)
    {
        var uri = PublicMediaDelivery.RequirePublicHttpsUri(url);
        var fallback = format?.Equals("webm", StringComparison.OrdinalIgnoreCase) == true
            || uri.AbsolutePath.EndsWith(".webm", StringComparison.OrdinalIgnoreCase) ? "video/webm" : "video/mp4";
        var (data, mime) = await PublicMediaDelivery.DownloadAsync(client, url, fallback, InlineLimit, ct);
        return Completed(data, mime);
    }

    internal static VideoOperationCompletedResult Completed(string data, string mime)
        => new() { Videos = [new() { Type = "base64", Data = data, MediaType = mime }] };

    internal static string Failure(JsonElement body, string key, string fallback)
        => ProviderErrorText.Sanitize(String(Property(body, "error"), "message") ?? String(body, "error"), [key]) ?? fallback;
}
