using System.Buffers.Binary;
using System.Net.Http.Headers;

namespace Streaik.Providers;

internal static class HttpSpeechAudio
{
    internal static Dictionary<string, string> Headers(HttpResponseMessage response, string key, params string[] included)
    {
        var headers = NativeHttp.SafeResponseMetadataHeaders(response);
        foreach (var name in included)
            if (response.Headers.TryGetValues(name, out var values) || response.Content.Headers.TryGetValues(name, out values))
                headers[name] = string.Join(", ", values);
        foreach (var (name, value) in headers.ToArray())
            if (value.Contains(key, StringComparison.Ordinal)) headers.Remove(name);
        return headers;
    }

    internal static SpeechProviderResponse Take(HttpResponseMessage upstream, string id, Dictionary<string, string> headers,
        string format, int? rate = null, string? encoding = null, HttpContent? replacement = null)
    {
        var content = replacement ?? upstream.Content;
        if (replacement is null) upstream.Content = null;
        var result = new SpeechProviderResponse(content, NativeMediaOptions.Metadata(id,
            new { headers, audioFormat = format, sampleRate = rate, encoding })) { ResponseHeaders = headers };
        if (upstream.Headers.CacheControl is { } cache) result.Headers.CacheControl = cache;
        return result;
    }

    internal static async Task<HttpContent> WaveAsync(HttpContent content, int rate, string encoding, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[32 * 1024];
        while (await stream.ReadAsync(chunk, ct) is > 0 and var read)
        {
            if (buffer.Length + read > 32 * 1024 * 1024) throw new ProviderRequestException("Audio exceeds the inline size limit.", 413);
            buffer.Write(chunk, 0, read);
        }
        return Wave(buffer.GetBuffer().AsSpan(0, (int)buffer.Length), rate, encoding);
    }

    internal static HttpContent Wave(ReadOnlySpan<byte> audio, int rate, string encoding)
    {
        var (codec, width) = encoding switch { "float32" => (3, 4), "mulaw" => (7, 1), _ => (1, 2) };
        if (audio.Length == 0 || audio.Length % width != 0) throw new IOException("Upstream returned incomplete audio samples.");
        var offset = codec == 1 ? 44 : 58;
        var bytes = new byte[offset + audio.Length + (audio.Length & 1)];
        "RIFF"u8.CopyTo(bytes);
        Number(4, bytes.Length - 8);
        "WAVEfmt "u8.CopyTo(bytes.AsSpan(8));
        Number(16, codec == 1 ? 16 : 18);
        Short(20, codec); Short(22, 1);
        Number(24, rate); Number(28, rate * width);
        Short(32, width); Short(34, width * 8);
        if (codec != 1)
        {
            "fact"u8.CopyTo(bytes.AsSpan(38));
            Number(42, 4); Number(46, audio.Length / width);
        }
        "data"u8.CopyTo(bytes.AsSpan(offset - 8));
        Number(offset - 4, audio.Length);
        audio.CopyTo(bytes.AsSpan(offset));
        return new ByteArrayContent(bytes) { Headers = { ContentType = new MediaTypeHeaderValue("audio/wav") } };

        void Short(int i, int value) => BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i), (short)value);
        void Number(int i, int value) => BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(i), value);
    }
}
