using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class LunaRouteProvider
{
    internal const string ContentClient = "lunaroute-content";
    private readonly CompatibleTranscriptionEndpoints transcripts = new(clients, credentials, Id, path: "audio/transcriptions",
        includeResponseMetadata: true, acceptPlainText: true, sanitizeResponseMetadata: true, bracketBatchArrays: true,
        prepareFields: PrepareTranscription, errorCode: ErrorCode, maxMultipartBytes: 25 * 1024 * 1024);

    protected override Dictionary<string, JsonElement> EmbeddingPayload(OpenAIEmbeddingRequest request)
    {
        // Keep one content item per vector; do not flatten, reorder or fetch caller-supplied media.
        var input = request.Input;
        if (input.ValueKind == JsonValueKind.Array && input.GetArrayLength() == 0) throw new ProviderRequestException("Empty embedding batch.");
        foreach (var item in input.ValueKind == JsonValueKind.Array ? Array(input) : [input])
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString()!.Length > 0) continue;
            var parts = Property(item, "content");
            if (parts.ValueKind != JsonValueKind.Array || parts.GetArrayLength() == 0)
                throw new ProviderRequestException("LunaRoute embeddings require strings or nonempty content items.");
            foreach (var part in Array(parts))
            {
                var name = String(part, "type") switch
                {
                    "input_text" or "text" when String(part, "text") != null => null,
                    "input_image" or "image_url" => "image",
                    "input_video" or "video_url" => "video",
                    "input_audio" or "audio_url" => "audio",
                    _ => throw new ProviderRequestException("Invalid LunaRoute embedding part.")
                };
                if (name == null) continue;
                var media = Property(part, name + "_url");
                var url = media.ValueKind == JsonValueKind.String ? media.GetString() : String(media, "url");
                var comma = url?.IndexOf(',') ?? -1;
                if (url == null || !url.StartsWith("data:" + name + "/", StringComparison.OrdinalIgnoreCase) || comma < 0 || comma == url.Length - 1
                    || !url.AsSpan(0, comma).EndsWith(";base64", StringComparison.OrdinalIgnoreCase) || !System.Buffers.Text.Base64.IsValid(url.AsSpan(comma + 1)))
                    throw new ProviderRequestException("LunaRoute embedding media must be inline base64 data URLs.");
            }
        }
        return NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
    }

    private static void PrepareTranscription(Dictionary<string, JsonElement> fields)
    {
        if (fields.Keys.Any(k => k is not ("language" or "prompt" or "temperature" or "response_format" or "timestamp_granularities" or "timestamp_granularities[]"))
            || NativeMediaOptions.StringOption(fields, "response_format") is not (null or "json" or "verbose_json" or "text"))
            throw new ProviderRequestException("Unsupported LunaRoute transcription parameter.");
        if (fields.Remove("timestamp_granularities", out var times) && !fields.TryAdd("timestamp_granularities[]", times))
            throw new ProviderRequestException("Duplicate timestamp settings.");
        if (fields.ContainsKey("timestamp_granularities[]") && NativeMediaOptions.StringOption(fields, "response_format") is not (null or "verbose_json"))
            throw new ProviderRequestException("Timestamps require verbose_json.");
    }

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.ContainsKey("stream") || request.Files.Count != 1)
            throw new ProviderRequestException("LunaRoute requires one file and does not support transcription streaming.", 422);
        return transcripts.NativeAsync(model, request, headers, ct, bracketArrays: true);
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (options?.ContainsKey("stream") == true) throw new ProviderRequestException("LunaRoute transcription is buffered.", 422);
        var result = await transcripts.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);
        var native = result.ProviderMetadata![Id];
        if (Property(native, "words") is { ValueKind: JsonValueKind.Array } words)
            result.Words = Array(words).Select(word => new TranscriptionSegment { Text = word.GetProperty("word").GetString()!,
                StartSecond = word.GetProperty("start").GetDouble(), EndSecond = word.GetProperty("end").GetDouble() }).ToArray();
        result.Usage = UsageCounts(native, "duration");
        return result;
    }

    // Only the read-by-ID contract is documented. Do not register an image capability until generation/edit responses can be mapped.
    public async Task<(string Data, string Mime)> ReadImageAsync(string id, string mime, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(id) || id is "." or "..") throw new ProviderRequestException("Invalid image ID.");
        if (!mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) throw new ProviderRequestException("Expected an image media type.");
        using var api = CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"images/{Uri.EscapeDataString(id)}/content");
        ChatAuth()(request.Headers);
        using var response = await api.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode != HttpStatusCode.Found || response.Headers.Location is not { IsAbsoluteUri: true } location)
            throw new IOException("Expected a signed LunaRoute image redirect.");
        using var storage = CreateClient(ContentClient);
        return await PublicMediaDelivery.DownloadAsync(storage, location.AbsoluteUri, mime, 32 * 1024 * 1024, ct);
    }
}
