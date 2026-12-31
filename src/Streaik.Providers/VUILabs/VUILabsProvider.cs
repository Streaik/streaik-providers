using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class VUILabsRegistration
{
    public static IServiceCollection AddVUILabs(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, VUILabsProvider.Id, "https://api.vuilabs.ai/v1/");
        return services.AddProvider<VUILabsProvider>(VUILabsProvider.Id);
    }
}

internal sealed class VUILabsProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IStreamingSpeechProvider, IChatAudioRoutingProvider
{
    internal const string Id = "vuilabs";
    private const string Luna = "luna-tts-1.5";
    public bool IsSpeechModel(string model) => model == Luna || model.StartsWith(Luna + "/", StringComparison.Ordinal);
    public bool IsTranscriptionModel(string model) => false;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var key = credentials.GetApiKey(Id);
        if (string.IsNullOrWhiteSpace(key)) yield break;
        await foreach (var model in StaticModelListing.ListAsync(Id, key, ct)) yield return model;
        using var client = clients.CreateClient(Id);
        var voices = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in new[] { "all", "personal" })
        {
            var path = $"voices?source={source}&model_id={Luna}&page_size=100";
            var cursors = new HashSet<string>(StringComparer.Ordinal);
            string? cursor = null;
            do
            {
                var url = cursor == null ? path : path + "&cursor=" + Uri.EscapeDataString(cursor);
                var page = await NativeHttp.GetAsync<JsonElement>(client, url, h => h.Add("X-API-Key", key), ct);
                if (Property(page, "voices").ValueKind != JsonValueKind.Array) throw new JsonException("Invalid VUI Labs voice catalog.");
                foreach (var row in Array(Property(page, "voices")))
                {
                    if (String(row, "voice_id") is not { Length: > 0 } voice || voice is "." or ".." ||
                        voice.Any(c => char.IsControl(c) || c is '/' or '\\' or '?' or '#') || voice.Contains(key, StringComparison.Ordinal) ||
                        Property(row, "supported_model_ids") is { ValueKind: JsonValueKind.Array } models && !models.EnumerateArray().Any(v => v.ValueEquals(Luna)) ||
                        !voices.Add(voice)) continue;
                    var safe = SafeResult(row, key);
                    var description = String(safe, "description");
                    if (String(safe, "preview_url") is { } preview && Uri.TryCreate(preview, UriKind.Absolute, out var uri) && uri.Scheme == "https")
                        description = string.IsNullOrEmpty(description) ? preview : description + "\n" + preview;
                    yield return new() { Id = Luna + "/" + voice, Name = String(safe, "name") ?? voice, Description = description,
                        Type = "speech", OwnedBy = "VUI Labs", Tags = ["voice"] };
                }
                if (Property(page, "has_more").ValueKind == JsonValueKind.False) break;
                cursor = String(page, "next_cursor");
                if (string.IsNullOrEmpty(cursor) || !cursors.Add(cursor)) throw new JsonException("Invalid VUI Labs voice cursor.");
            } while (true);
        }
    }

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SynthesizeAsync(request, false, ct);

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SynthesizeAsync(request, true, ct);

    private async Task<HttpResponseMessage> SynthesizeAsync(AudioSpeechRequest request, bool stream, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model) || request.StreamFormat is not (null or "" or "audio" or "sse"))
            throw new ProviderRequestException("Choose Luna-TTS 1.5 with binary audio.", 400);
        var options = Read(Id, request.AdditionalProperties, new HashSet<string>(), legacyMetadata: true);
        var voice = request.Model == Luna ? request.Voice ?? StringOption(options, "voice_id") : request.Model[(Luna.Length + 1)..];
        var format = (request.ResponseFormat ?? StringOption(options, "audio_format") ?? "wav") switch
        {
            "audio/pcm" => "pcm", "audio/wav" => "wav", var other => other
        };
        if (string.IsNullOrWhiteSpace(voice) || format is not ("wav" or "pcm"))
            throw new ProviderRequestException("Choose a VUI Labs voice and WAV or PCM output.", 400);
        var body = new Dictionary<string, object> { ["text"] = request.Input, ["model_id"] = Luna, ["voice_id"] = voice, ["audio_format"] = format };
        foreach (var (name, value) in options)
            if (name is "language" or "similarity" or "text_normalization" || !stream && name is "volume" or "expressivity" or "speed")
                body[name] = value;
        if (!stream && request.Speed.HasValue) body["speed"] = request.Speed.Value;
        using var client = clients.CreateClient(Id);
        using var post = new HttpRequestMessage(HttpMethod.Post, stream ? "text-to-speech/stream" : "text-to-speech") { Content = JsonContent.Create(body) };
        post.Headers.Add("X-API-Key", RequiredKey(credentials, Id));
        using var response = await client.SendAsync(post, HttpCompletionOption.ResponseHeadersRead, ct);
        var type = response.Content.Headers.ContentType?.MediaType;
        if (!response.IsSuccessStatusCode || type != "audio/" + format || response.Content.Headers.ContentLength == 0)
        {
            int? code = null;
            if (type == "application/json")
            {
                var error = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
                if (Property(error, "error_code") is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out var value)) code = value;
            }
            throw new ProviderRequestException($"VUI Labs rejected synthesis (code {code ?? (int)response.StatusCode}).",
                response.IsSuccessStatusCode ? 422 : (int)response.StatusCode);
        }
        var details = new Dictionary<string, object> { ["audioFormat"] = format };
        var audioHeaders = new Dictionary<string, string>();
        foreach (var name in new[] { "X-Audio-Sample-Rate", "X-Audio-Channels", "X-Audio-Bit-Depth", "X-Luna-Billable-Characters" })
            if (response.Headers.TryGetValues(name, out var values) && int.TryParse(string.Join(',', values), NumberStyles.None, CultureInfo.InvariantCulture, out var count))
            {
                details[name] = count;
                audioHeaders[name] = count.ToString(CultureInfo.InvariantCulture);
            }
        if (format == "pcm" && (details.GetValueOrDefault("X-Audio-Sample-Rate") is not int or <= 0 ||
            details.GetValueOrDefault("X-Audio-Channels") is not int or <= 0 || details.GetValueOrDefault("X-Audio-Bit-Depth") is not 16))
            throw new JsonException("Missing VUI Labs PCM format.");
        var frameSize = 1;
        if (format == "pcm")
        {
            details["sampleRate"] = details["X-Audio-Sample-Rate"];
            var channels = (int)details["X-Audio-Channels"];
            if (channels > 8192) throw new JsonException("Invalid VUI Labs channel count.");
            frameSize = channels * 2;
        }
        JsonElement? usage = null;
        decimal? cost = null;
        if (details.GetValueOrDefault("X-Luna-Billable-Characters") is int characters)
        {
            usage = JsonSerializer.SerializeToElement(new { billable_characters = characters });
            details["usage"] = usage.Value;
            cost = characters * 0.000015m;
        }
        var content = response.Content;
        var bytes = await content.ReadAsStreamAsync(ct);
        response.Content = new StreamContent(new AudioStream(content, bytes, frameSize));
        foreach (var header in content.Headers) response.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
        var result = SpeechProviderResponse.TakeAudio(response, body, ReportedProviderCost.Attach(Metadata(Id, details), cost), usage);
        foreach (var (name, value) in audioHeaders) result.ResponseHeaders![name] = value;
        return result;
    }

    // HTTP reads may split a PCM frame. Complete it before the Gateway frames the chunk as a speech event.
    private sealed class AudioStream(HttpContent owner, Stream source, int frameSize) : Stream
    {
        private long delivered;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (buffer.IsEmpty) return 0;
            var size = buffer.Length < frameSize ? buffer.Length : buffer.Length - buffer.Length % frameSize;
            var count = await source.ReadAsync(buffer[..size], ct);
            if (count == 0)
            {
                if (delivered == 0 || delivered % frameSize != 0 || owner.Headers.ContentLength is long expected && expected != delivered)
                    throw new EndOfStreamException("Incomplete VUI Labs audio.");
                return 0;
            }
            var tail = (int)((delivered + count) % frameSize);
            if (tail > 0 && frameSize - tail <= size - count)
            {
                await source.ReadExactlyAsync(buffer.Slice(count, frameSize - tail), ct);
                count += frameSize - tail;
            }
            delivered += count;
            return count;
        }
        public override Task<int> ReadAsync(byte[] b, int i, int n, CancellationToken ct) => ReadAsync(b.AsMemory(i, n), ct).AsTask();
        public override int Read(byte[] b, int i, int n) => ReadAsync(b.AsMemory(i, n)).AsTask().GetAwaiter().GetResult();
        protected override void Dispose(bool disposing) { if (disposing) owner.Dispose(); base.Dispose(disposing); }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => delivered; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
