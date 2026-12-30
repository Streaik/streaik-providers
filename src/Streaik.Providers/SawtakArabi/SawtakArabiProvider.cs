using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class SawtakArabiRegistration
{
    public static IServiceCollection AddSawtakArabi(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SawtakArabiProvider.Id, "https://api.sawtakarabi.ai/v1/");
        return services.AddProvider<SawtakArabiProvider>(SawtakArabiProvider.Id, "Idempotency-Key");
    }
}

internal sealed class SawtakArabiProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IStreamingSpeechProvider, IChatAudioRoutingProvider
{
    internal const string Id = "sawtakarabi";
    private const string ModelId = "arabic-tts-1";
    internal Action<decimal>? InterruptedCharge { get; set; }
    public bool IsSpeechModel(string model) => model == ModelId || model.StartsWith(ModelId + "/", StringComparison.Ordinal);
    public bool IsTranscriptionModel(string model) => false;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var key = credentials.GetApiKey(Id);
        if (string.IsNullOrWhiteSpace(key)) yield break;
        yield return new() { Id = ModelId, Name = "Sawtak Arabi", Type = "speech", OwnedBy = Id };
        using var client = clients.CreateClient(Id);
        var voices = new HashSet<string>();
        var cursors = new HashSet<string>();
        var path = "voices?limit=100";
        while (true)
        {
            var page = await NativeHttp.GetAsync<JsonElement>(client, path, NativeHttp.Bearer(key), ct);
            foreach (var row in Array(Property(page, "data")))
            {
                if (String(row, "status") != "ready" || String(row, "id") is not { } voice || !LyravoxProvider.VoiceId(voice)
                    || voice.Contains(key, StringComparison.Ordinal) || !voices.Add(voice)) continue;
                var safe = SafeResult(row, key);
                var dialect = String(Property(safe, "labels"), "dialect");
                yield return new() { Id = ModelId + "/" + voice, Type = "speech", OwnedBy = Id, Tags = ["voice"],
                    Name = (String(safe, "name") ?? voice) + (dialect is null ? "" : " · " + dialect), Description = String(safe, "description") };
            }
            if (Property(page, "has_more").ValueKind != JsonValueKind.True) yield break;
            if (String(page, "next_cursor") is not { Length: > 0 } cursor || !cursors.Add(cursor)) throw new JsonException("Invalid voice cursor.");
            path = "voices?limit=100&after=" + Uri.EscapeDataString(cursor);
        }
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var audio = (SpeechProviderResponse)await SpeakStreamingAsync(request, headers, ct);
        await audio.Content.LoadIntoBufferAsync(128 * 1024 * 1024, ct);
        var bytes = await audio.Content.ReadAsByteArrayAsync(ct);
        if (audio.Content.Headers.ContentType?.MediaType == "audio/wav")
        {
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), bytes.Length - 8);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(40), bytes.Length - 44);
        }
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = audio.Content.Headers.ContentType;
        return new SpeechProviderResponse(content, audio.ProviderMetadata) { ResponseHeaders = audio.ResponseHeaders };
    }

    public async Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var options = Read(Id, request.AdditionalProperties, new HashSet<string>(), legacyMetadata: true);
        var format = (request.ResponseFormat ?? StringOption(options, "response_format") ?? "pcm").ToLowerInvariant();
        if (!IsSpeechModel(request.Model) || format is not ("pcm" or "wav") || request.StreamFormat is not (null or "" or "audio"))
            throw new ProviderRequestException("Sawtak supports Arabic TTS with binary PCM or WAV output.", 422);
        var voice = request.Model == ModelId ? request.Voice ?? StringOption(options, "voice") : request.Model[(ModelId.Length + 1)..];
        if (string.IsNullOrWhiteSpace(voice) || string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("Voice and text are required.");
        var body = options.Where(p => p.Key is "sample_rate" or "normalize_text" or "enhance_pronunciation" or "cfg_value" or "temperature")
            .ToDictionary(p => p.Key, p => p.Value);
        if (body.TryGetValue("sample_rate", out var rate) && (rate.ValueKind != JsonValueKind.Number || !rate.TryGetInt32(out var hz) || hz is < 8000 or > 48000))
            throw new ProviderRequestException("Invalid Sawtak sample rate.");
        Set(body, "model", ModelId);
        Set(body, "voice", voice);
        Set(body, "input", request.Input);
        Set(body, "response_format", format);
        var key = RequiredKey(credentials, Id);
        var sent = new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase);
        sent.TryAdd("Idempotency-Key", Guid.NewGuid().ToString("N"));
        using var client = clients.CreateClient(Id);
        using var message = NativeHttp.Post("audio/speech", body, NativeHttp.Bearer(key), sent, Json, "audio/*");
        var response = await NativeHttp.SendAsync(client, message, ct);
        try
        {
            string? Header(string name) => response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;
            if (response.Content.Headers.ContentType?.MediaType != "audio/" + format || Header("X-Request-Id") is not { } operation
                || !NativeVideoMedia.ValidId(operation) || operation.Contains(key, StringComparison.Ordinal)
                || !int.TryParse(Header("X-Sample-Rate") ?? Header("X-Audio-Sample-Rate"), out var sampleRate) || sampleRate is < 8000 or > 48000
                || (Header("X-Channels") ?? Header("X-Audio-Channels")) is not (null or "1")) throw new IOException("Invalid Sawtak speech headers.");
            var metadata = Metadata(Id, new { audioFormat = format, sampleRate, channels = 1, operation });
            var stream = new VerifiedAudio(response, await response.Content.ReadAsStreamAsync(ct), format == "wav",
                (count, cancel) => SettleAsync(key, operation, count, cancel, metadata));
            var content = new StreamContent(stream);
            content.Headers.ContentType = response.Content.Headers.ContentType;
            return new SpeechProviderResponse(content, metadata) { ResponseHeaders = new() { ["X-Request-Id"] = operation,
                ["X-Sample-Rate"] = sampleRate.ToString(System.Globalization.CultureInfo.InvariantCulture), ["X-Channels"] = "1", ["Cache-Control"] = "no-store" } };
        }
        catch { response.Dispose(); throw; }
    }

    private async Task SettleAsync(string key, string id, long count, bool cancel, Dictionary<string, JsonElement> metadata)
    {
        using var client = clients.CreateClient(Id);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var path = "operations/" + Uri.EscapeDataString(id);
        if (cancel)
        {
            using var stop = new HttpRequestMessage(HttpMethod.Post, path + "/cancel");
            stop.Headers.Authorization = new("Bearer", key);
            using var ignored = await client.SendAsync(stop, deadline.Token);
        }
        while (true)
        {
            var result = await NativeHttp.GetAsync<JsonElement>(client, path, NativeHttp.Bearer(key), deadline.Token);
            if (String(result, "id") != id) throw new IOException("Sawtak operation mismatch.");
            if (String(result, "state") == "pending") { await Task.Delay(350, deadline.Token); continue; }
            if (String(result, "state") != "terminal") throw new IOException("Unconfirmed Sawtak operation.");
            var charge = ReportedProviderCost.Amount(Property(result, "charged_micros")) / 1_000_000m;
            if (cancel || String(result, "outcome") != "completed" || count <= 0 || count % 2 != 0
                || Property(result, "completion_bytes") is not { ValueKind: JsonValueKind.Number } bytes || !bytes.TryGetInt64(out var expected) || count != expected)
            {
                if (charge.HasValue) InterruptedCharge?.Invoke(charge.Value);
                throw new IOException("Incomplete Sawtak audio.");
            }
            var details = ToObject(metadata[Id]);
            details["operation"] = ToObject(SafeResult(result, key));
            metadata[Id] = JsonSerializer.SerializeToElement(details);
            ReportedProviderCost.Attach(metadata, charge);
            return;
        }
    }

    private sealed class VerifiedAudio(HttpResponseMessage owner, Stream source, bool wav, Func<long, bool, Task> settle) : Stream
    {
        private readonly byte[] header = wav ? new byte[44] : [];
        private int offset;
        private long count;
        private Task? settlement;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (buffer.IsEmpty) return 0;
            if (settlement != null) { await settlement; return 0; }
            try
            {
                if (offset < header.Length)
                {
                    if (offset == 0)
                    {
                        await source.ReadExactlyAsync(header, ct);
                        if (!header.AsSpan(0, 4).SequenceEqual("RIFF"u8) || !header.AsSpan(8, 4).SequenceEqual("WAVE"u8)
                            || !header.AsSpan(36, 4).SequenceEqual("data"u8)) throw new IOException("Invalid Sawtak WAV.");
                    }
                    var size = Math.Min(header.Length - offset, buffer.Length);
                    header.AsMemory(offset, size).CopyTo(buffer);
                    offset += size;
                    return size;
                }
                var n = await source.ReadAsync(buffer, ct);
                count += n;
                if (n > 0 && (count & 1) != 0 && n < buffer.Length)
                {
                    await source.ReadExactlyAsync(buffer.Slice(n, 1), ct);
                    count++; n++;
                }
                if (n == 0) await (settlement = settle(count, false));
                return n;
            }
            catch { await AbortAsync(); throw; }
        }
        private async Task AbortAsync()
        {
            if (settlement != null) return;
            try { await (settlement = settle(count, true)); } catch (Exception) { /* Preserve original stream failure. */ }
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) { owner.Dispose(); _ = AbortAsync(); }
            base.Dispose(disposing);
        }
        public override async ValueTask DisposeAsync() { await AbortAsync(); Dispose(); }
        public override Task<int> ReadAsync(byte[] b, int i, int n, CancellationToken ct) => ReadAsync(b.AsMemory(i, n), ct).AsTask();
        public override int Read(byte[] b, int i, int n) => ReadAsync(b, i, n).GetAwaiter().GetResult();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => count + offset; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
