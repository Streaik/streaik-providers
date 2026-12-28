using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal static class SpeechWire
{
    internal static async IAsyncEnumerable<StreamingSpeechPart> CompletedAsync(Func<CancellationToken, Task<HttpResponseMessage>> send,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var response = await send(ct);
        using var stream = await response.Content.ReadAsStreamAsync(ct);
        var audio = await BoundedBase64Async(stream, 25 * 1024 * 1024, ct);
        if (audio.Length == 0) throw new IOException("The provider returned empty speech audio.");
        yield return new SpeechStreamStartPart();
        yield return new SpeechAudioPart { Audio = audio };
        yield return new SpeechFinishPart { ProviderMetadata = (response as SpeechProviderResponse)?.ProviderMetadata };
    }

    internal static string Format(string? format) => format?.Trim().ToLowerInvariant() switch
    {
        null or "" or "audio/mpeg" or "audio/mp3" or "mpeg" => "mp3",
        "audio/x-wav" => "wav",
        var value when value.StartsWith("audio/", StringComparison.Ordinal) => value[6..],
        var value => value
    };

    internal static async Task<HttpResponseMessage> SendAsync(HttpClient client, string provider, Dictionary<string, JsonElement> payload,
        Action<HttpRequestHeaders> auth, IReadOnlyDictionary<string, string> headers, string format, bool sse, CancellationToken ct, string path = "audio/speech",
        Func<HttpResponseMessage, Dictionary<string, JsonElement>>? responseMetadata = null,
        Func<HttpResponseMessage, Dictionary<string, string>>? responseHeaders = null)
    {
        using (client)
        using (var outbound = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(payload, options: Json) })
        {
            auth(outbound.Headers);
            NativeHttp.ApplyHeaders(outbound, headers);
            if (sse) outbound.Headers.Accept.ParseAdd("text/event-stream");
            using var upstream = await NativeHttp.SendAsync(client, outbound, ct);
            var audio = upstream.Content;
            if (audio.Headers.ContentType?.MediaType is null or "application/octet-stream")
                audio.Headers.ContentType = new(format switch
                {
                    "mp3" => "audio/mpeg", "wav" or "wave" => "audio/wav", "aac" => "audio/aac", "opus" => "audio/opus", "flac" => "audio/flac",
                    _ when format.StartsWith("pcm", StringComparison.Ordinal) => "audio/pcm",
                    _ when format.StartsWith("ulaw", StringComparison.Ordinal) => "audio/basic",
                    _ => "application/octet-stream"
                });
            var captured = responseHeaders?.Invoke(upstream);
            var result = new SpeechProviderResponse(audio, responseMetadata?.Invoke(upstream) ?? NativeMediaOptions.Metadata(provider, new
            {
                contentType = audio.Headers.ContentType?.MediaType, contentLength = audio.Headers.ContentLength,
                headers = captured ?? NativeHttp.SafeResponseMetadataHeaders(upstream)
            })) { ResponseHeaders = captured };
            upstream.Content = null;
            return result;
        }
    }
}
