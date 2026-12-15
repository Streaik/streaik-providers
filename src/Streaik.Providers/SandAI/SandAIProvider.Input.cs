using System.Net.Http.Headers;
using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeVideoMedia;

namespace Streaik.Providers.SandAI;

internal sealed partial class SandAIProvider
{
    private sealed record Part(string? Family, string Value, string? MediaType = null, string? Role = null);

    private static (Dictionary<string, JsonElement> Body, List<Part> Parts, bool Ark) Prepare(VideoRequest request)
    {
        var body = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, Controls);
        NativeMediaOptions.Set(body, "model", request.Model);
        var hasNative = body.Remove("parts", out var native);
        var hasArk = body.Remove("content", out var arkContent);
        var frames = (request.FrameImages ?? []).ToArray();
        var references = (request.InputReferences ?? []).ToArray();
        var prompt = request.Prompt;
        bool ark;
        List<Part> parts;
        if (hasNative || hasArk)
        {
            if (hasNative && hasArk || request.Image is not null || frames.Length + references.Length > 0)
                throw new ProviderRequestException("Use either Sand AI native parts or standard video attachments, not both.", 422);
            ark = hasArk;
            parts = ReadParts(hasArk ? arkContent : native, ark);
        }
        else
        {
            ark = frames.Length > 0 || request.Image is not null || string.IsNullOrWhiteSpace(prompt);
            parts = [];
            if (!string.IsNullOrWhiteSpace(prompt)) parts.Add(new(null, prompt));
            if (request.Image is not null) parts.Add(ReadFile(request.Image, "image", "first_frame"));
            foreach (var frame in frames)
            {
                if (frame?.FrameType is not ("first_frame" or "last_frame")) throw new ProviderRequestException("Invalid Sand AI frame role.", 422);
                parts.Add(ReadFile(frame.Image, "image", frame.FrameType));
            }
            foreach (var file in references) parts.Add(ReadFile(file));
        }
        ValidateParts(parts, ark);

        Rename("aspectRatio", "ratio");
        Rename("generateAudio", "generate_audio");
        Rename("enhancePrompt", "enhance_prompt");
        Rename("safetyIdentifier", "safety_identifier");
        if (!body.ContainsKey("duration") && request.Duration is { } duration)
        {
            if (duration != Math.Truncate(duration) || duration is < int.MinValue or > int.MaxValue)
                throw new ProviderRequestException("Sand AI video duration must be in whole seconds.", 422);
            Default(body, "duration", (int)duration);
        }
        Default(body, "duration", -1);
        Default(body, ark ? "ratio" : "aspectRatio", request.AspectRatio ?? "adaptive");
        if (request.Resolution is { } resolution) Default(body, "resolution", resolution);
        if (request.Seed is { } seed) Default(body, "seed", seed);
        if (request.GenerateAudio is { } audio) Default(body, ark ? "generate_audio" : "generateAudio", audio);
        if (request.Fps is not null) throw new ProviderRequestException("Sand AI does not take a frame rate option.", 422);
        return (body, parts, ark);

        void Rename(string v2, string compatible)
        {
            var (from, to) = ark ? (v2, compatible) : (compatible, v2);
            if (body.Remove(from, out var value)) body.TryAdd(to, value);
        }
    }

    private static Part ReadFile(VideoFile? file, string? family = null, string? role = null)
    {
        var value = file is VideoFileUrl url ? url.Url : file?.Data;
        family ??= Family(file) ?? (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == "https"
            ? FamilyFromExtension(Path.GetExtension(uri.AbsolutePath)) : null);
        if (family is not ("image" or "video" or "audio") || string.IsNullOrWhiteSpace(value))
            throw new ProviderRequestException("Provide a Sand AI image, video or audio reference with a recognized media type.", 422);
        return new(family, value, file?.MediaType, role);
    }

    private static List<Part> ReadParts(JsonElement values, bool ark)
    {
        if (values.ValueKind != JsonValueKind.Array || values.GetArrayLength() is < 1 or > 21)
            throw new ProviderRequestException("Sand AI requires 1–21 content parts.", 422);
        var parts = new List<Part>();
        foreach (var item in values.EnumerateArray())
        {
            var type = String(item, "type");
            if (type == "text") { parts.Add(new(null, String(item, "text") ?? "")); continue; }
            var family = (ark, type) switch
            {
                (true, "image_url") or (false, "reference_image") => "image",
                (true, "video_url") or (false, "reference_video") => "video",
                (true, "audio_url") or (false, "reference_audio") => "audio",
                _ => throw new ProviderRequestException("Invalid Sand AI content part type.", 422)
            };
            var media = Property(item, ark ? type! : family);
            var url = String(media, "url");
            var assetId = ark ? null : String(media, "assetId");
            if ((url is null) == (assetId is null) || assetId is not null && !ValidDecimalId(assetId))
                throw new ProviderRequestException("Provide exactly one valid Sand AI media URL or asset ID.", 422);
            var role = ark ? String(item, "role") : null;
            if (ark && role is null && family == "image"
                && values.EnumerateArray().Count(value => String(value, "type") != "text") == 1) role = "first_frame";
            if (ark && role is null || !ark && Property(item, "role").ValueKind != JsonValueKind.Undefined)
                throw new ProviderRequestException("Invalid Sand AI media role for the selected API.", 422);
            parts.Add(new(family, url ?? "asset://" + assetId, Role: role));
        }
        return parts;
    }

    private static void ValidateParts(List<Part> parts, bool ark)
    {
        if (parts.Count is < 1 or > 21) throw new ProviderRequestException("Sand AI requires 1–21 content parts.", 422);
        var text = parts.Where(part => part.Family is null).ToArray();
        var media = parts.Where(part => part.Family is not null).ToArray();
        if (text.Length > 1 || text.Length == 0 && (!ark || media.Length == 0) || text.Any(part => string.IsNullOrWhiteSpace(part.Value) || part.Value.EnumerateRunes().Count() > 15_000))
            throw new ProviderRequestException("Sand AI requires one nonblank prompt of at most 15,000 characters, except for Ark media-only generation.", 422);
        var first = media.Count(part => part.Role == "first_frame");
        var last = media.Count(part => part.Role == "last_frame");
        if ((first + last > 0 && (!ark || first != 1 || last > 1 || media.Length != first + last))
            || media.Any(part => part.Role is { } role && role != "reference_" + part.Family && !(part.Family == "image" && role is "first_frame" or "last_frame")))
            throw new ProviderRequestException("Sand AI frame mode requires a first image, an optional last image, and no general references.", 422);
        if (media.Count(part => part.Family == "image") > 10 || media.Count(part => part.Family == "video") > 5 || media.Count(part => part.Family == "audio") > 5)
            throw new ProviderRequestException("Sand AI supports up to 10 image, 5 video and 5 audio references.", 422);
        foreach (var part in media)
            if (part.Value.StartsWith("asset://", StringComparison.Ordinal) && !ValidDecimalId(part.Value[8..]))
                throw new ProviderRequestException("Invalid Sand AI asset ID.", 422);
    }

    private static async Task<string> UploadAsync(HttpClient client, HttpClient delivery, Part part, List<string> owned, string key,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var form = new MultipartFormDataContent();
        var family = part.Family!;
        var limit = family switch { "video" => 200_000_000, "audio" => 15_000_000, _ => 29_999_999 };
        if (part.Value.StartsWith("https:", StringComparison.OrdinalIgnoreCase))
        {
            if (part.Value.Length > 8192) throw new ProviderRequestException("Sand AI media URL is too long.", 422);
            try
            {
                var uri = PublicMediaDelivery.RequirePublicHttpsUri(part.Value);
                using var input = new HttpRequestMessage(HttpMethod.Get, uri);
                using var upstream = await delivery.SendAsync(input, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!upstream.IsSuccessStatusCode) throw new IOException();
                var mediaType = upstream.Content.Headers.ContentType?.MediaType ?? part.MediaType;
                var extension = Extension(mediaType) ?? Path.GetExtension(uri.AbsolutePath).ToLowerInvariant();
                if (FamilyFromExtension(extension) != family) throw new ProviderRequestException("Unsupported Sand AI reference media format.", 415);
                if (upstream.Content.Headers.ContentLength > limit) throw new ProviderRequestException("Sand AI reference exceeds its file size limit.", 413);
                await using var stream = await upstream.Content.ReadAsStreamAsync(ct);
                var buffered = new MemoryStream();
                try
                {
                    var buffer = new byte[81920];
                    int count;
                    while ((count = await stream.ReadAsync(buffer, ct)) != 0)
                    {
                        if (buffered.Length + count > limit) throw new ProviderRequestException("Sand AI reference exceeds its file size limit.", 413);
                        await buffered.WriteAsync(buffer.AsMemory(0, count), ct);
                    }
                    if (buffered.Length == 0) throw new IOException();
                    buffered.Position = 0;
                    form.Add(new StreamContent(buffered), "file", "reference" + extension);
                }
                catch { buffered.Dispose(); throw; }
            }
            catch (Exception e) when (e is IOException or HttpRequestException)
            { throw new ProviderRequestException("Could not retrieve the Sand AI media reference from public HTTPS.", 422); }
        }
        else
        {
            var value = part.Value.AsSpan();
            var mediaType = part.MediaType;
            if (value.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                var separator = value.IndexOf(',');
                if (separator <= 12 || !value[..separator].EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
                    throw new ProviderRequestException("Invalid Sand AI Base64 media data URL.", 422);
                mediaType = value[5..(separator - 7)].ToString();
                value = value[(separator + 1)..];
            }
            var extension = Extension(mediaType);
            if (extension is null || FamilyFromExtension(extension) != family) throw new ProviderRequestException("Unsupported Sand AI reference media format.", 415);
            if (value.Length > (limit + 2L) / 3 * 4) throw new ProviderRequestException("Sand AI reference exceeds its file size limit.", 413);
            var buffer = new byte[Math.Min(limit, value.Length / 4 * 3)];
            if (!Convert.TryFromBase64Chars(value, buffer, out var written) || written == 0)
                throw new ProviderRequestException("Invalid or oversized Sand AI Base64 media.", 422);
            var content = new ByteArrayContent(buffer, 0, written);
            content.Headers.ContentType = new MediaTypeHeaderValue(mediaType!);
            form.Add(content, "file", "reference" + extension);
        }

        using var response = await SendAsync(client, HttpMethod.Post, AssetsPath, form, "Bearer", key, headers, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var id = ReadId(Property(raw, "id")) ?? throw new JsonException("Sand AI did not return a valid asset ID.");
        owned.Add(id);
        return id;
    }

    private static string? FamilyFromExtension(string? extension) => extension?.ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" or ".png" or ".webp" or ".bmp" or ".tiff" or ".tif" or ".gif" or ".heic" or ".heif" => "image",
        ".mp4" or ".mov" => "video",
        ".wav" or ".mp3" => "audio",
        _ => null
    };

    private static string? Extension(string? mediaType) => mediaType?.ToLowerInvariant() switch
    {
        "image/jpeg" or "image/jpg" => ".jpg", "image/png" => ".png", "image/webp" => ".webp", "image/bmp" => ".bmp",
        "image/tiff" => ".tiff", "image/gif" => ".gif", "image/heic" => ".heic", "image/heif" => ".heif",
        "video/mp4" => ".mp4", "video/quicktime" => ".mov", "audio/wav" or "audio/x-wav" or "audio/wave" => ".wav",
        "audio/mpeg" or "audio/mp3" => ".mp3", _ => null
    };
}
