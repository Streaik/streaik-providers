using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed class CometApiProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleTextProvider(clients, credentials, "cometapi", "messages"), ISpeechProvider, IChatAudioRoutingProvider
{
    private static readonly HashSet<string> SpeechFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "response_format", "stream_format", "stream" };

    bool IChatAudioRoutingProvider.IsSpeechModel(string model)
    {
        var name = model[(model.LastIndexOf('/') + 1)..].ToLowerInvariant();
        return name.Split('-', '_', '.').Any(part => part is "tts" or "cartesia" or "orpheus" or "kokoro" or "chatterbox")
            || name.Contains("text-to-speech", StringComparison.Ordinal);
    }

    bool IChatAudioRoutingProvider.IsTranscriptionModel(string model) => false;

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = NativeMediaOptions.Read(ProviderId, request.AdditionalProperties, SpeechFields);
        var voice = request.Voice ?? (payload.GetValueOrDefault("voice") is { ValueKind: JsonValueKind.String } option ? option.GetString() : null);
        if (string.IsNullOrWhiteSpace(request.Model) || string.IsNullOrWhiteSpace(request.Input) || string.IsNullOrWhiteSpace(voice))
            throw new ProviderRequestException("CometAPI speech requires a model, input and voice.");
        if (request.StreamFormat is not (null or "audio"))
            throw new ProviderRequestException("CometAPI does not expose native streaming speech.", 422);

        var format = string.IsNullOrWhiteSpace(request.ResponseFormat) ? "mp3" : request.ResponseFormat.Trim().ToLowerInvariant();
        payload["model"] = JsonSerializer.SerializeToElement(request.Model);
        payload["input"] = JsonSerializer.SerializeToElement(request.Input);
        NativeMediaOptions.Set(payload, "voice", voice);
        payload["response_format"] = JsonSerializer.SerializeToElement(format);
        if (request.Speed is { } speed) NativeMediaOptions.Set(payload, "speed", speed);
        if (request.Instructions is { } instructions) NativeMediaOptions.Set(payload, "instructions", instructions);

        using var client = CreateClient();
        using var upstream = new HttpRequestMessage(HttpMethod.Post, "audio/speech") { Content = JsonContent.Create(payload) };
        Bearer(ApiKey().Trim())(upstream.Headers);
        upstream.Headers.Accept.Add(new("audio/*"));
        NativeHttp.ApplyHeaders(upstream, headers);
        using var response = await NativeHttp.SendAsync(client, upstream, ct);
        var content = response.Content;
        if (content.Headers.ContentLength == 0) throw new IOException("CometAPI returned no speech audio.");
        var mime = content.Headers.ContentType?.MediaType;
        if (mime is null or "application/octet-stream")
            content.Headers.ContentType = new MediaTypeHeaderValue(format switch
            {
                "opus" => "audio/opus", "aac" => "audio/aac", "flac" => "audio/flac",
                "wav" => "audio/wav", "pcm" => "audio/pcm", _ => "audio/mpeg"
            });
        else if (!mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Unexpected CometAPI audio content type.");
        var metadata = NativeMediaOptions.Metadata(ProviderId, new { headers = NativeHttp.SafeResponseMetadataHeaders(response) });
        response.Content = null;
        return new SpeechProviderResponse(content, metadata);
    }
}
