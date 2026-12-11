using System.Net.Http.Json;
using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class HyperbolicProvider : ISpeechProvider
{
    private const int SpeechResponseLimit = 32 * 1024 * 1024;
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "text", "voice", "response_format", "stream", "stream_format", "instructions" };

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("Hyperbolic speech requires text.");
        if (!string.IsNullOrWhiteSpace(request.Instructions)) throw new ProviderRequestException("Hyperbolic speech does not support instructions.");
        if (SpeechWire.Format(request.ResponseFormat) != "mp3") throw new ProviderRequestException("Hyperbolic speech only supports MP3 output.");
        if (request.StreamFormat is not (null or "audio")) throw new ProviderRequestException("Hyperbolic speech does not support this stream format.");
        if (request.Speed is { } speed && (!double.IsFinite(speed) || speed < 0.1 || speed > 5))
            throw new ProviderRequestException("Hyperbolic speech speed must be between 0.1 and 5.");

        var payload = NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechControls);
        NativeMediaOptions.Set(payload, "text", request.Input);
        if (!string.IsNullOrWhiteSpace(request.Voice)) NativeMediaOptions.Set(payload, "speaker", request.Voice);
        if (request.Speed is { } value) NativeMediaOptions.Set(payload, "speed", value);

        var key = ApiKey();
        using var client = CreateClient();
        using var outgoing = new HttpRequestMessage(HttpMethod.Post, "audio/generation") { Content = JsonContent.Create(payload, options: Json) };
        ChatAuth()(outgoing.Headers);
        NativeHttp.ApplyHeaders(outgoing, headers);
        using var response = await NativeHttp.SendAsync(client, outgoing, ct);
        using var buffer = new MemoryStream();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var chunk = new byte[16384];
        while (await stream.ReadAsync(chunk, ct) is > 0 and var count)
        {
            if (buffer.Length + count > SpeechResponseLimit) throw new IOException("Hyperbolic speech response exceeds the inline size limit.");
            buffer.Write(chunk, 0, count);
        }
        using var document = JsonDocument.Parse(buffer.GetBuffer().AsMemory(0, (int)buffer.Length));
        var body = document.RootElement;
        var encoded = String(body, "audio");
        if (string.IsNullOrWhiteSpace(encoded)) throw new JsonException("Hyperbolic speech response is missing audio.");
        byte[] audio;
        try { audio = Convert.FromBase64String(encoded); }
        catch (FormatException exception) { throw new JsonException("Invalid Hyperbolic speech audio.", exception); }
        if (audio.Length == 0) throw new JsonException("Hyperbolic speech response is missing audio.");

        var content = new ByteArrayContent(audio);
        content.Headers.ContentType = new("audio/mpeg");
        return new SpeechProviderResponse(content, NativeMediaOptions.Metadata(Id, new
        {
            response = NativeMediaOptions.SafeMediaResult(body, key, [encoded]),
            headers = NativeHttp.SafeResponseMetadataHeaders(response)
        }));
    }
}
