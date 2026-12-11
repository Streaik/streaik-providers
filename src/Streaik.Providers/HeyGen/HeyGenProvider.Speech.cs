using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class HeyGenProvider
{
    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var result = await SpeechAsync(request, headers, ct);
        var content = new ByteArrayContent(Convert.FromBase64String(result.Base64));
        content.Headers.ContentType = new(result.Mime);
        return new SpeechProviderResponse(content, NativeMediaOptions.Metadata(Id, result.Metadata));
    }

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeechEvents([request], headers, false, ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Text is not { Length: > 0 } || request.Text.Any(part => part is null || part.Type != "text" || string.IsNullOrWhiteSpace(part.Text)))
            throw new ProviderRequestException("HeyGen speech requires nonempty text parts.");
        var defaults = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, Controls);
        var turns = request.Text.Select(part =>
        {
            var options = new Dictionary<string, JsonElement>(defaults, StringComparer.Ordinal);
            foreach (var (name, value) in NativeMediaOptions.ReadScoped(Id, part.ProviderOptions, Controls)) options[name] = value;
            if (request.Language is { } language) NativeMediaOptions.Set(options, "language", language);
            return new AudioSpeechRequest { Model = request.Model, Input = part.Text, Voice = part.Voice ?? request.Voice,
                Speed = request.Speed, ResponseFormat = request.OutputFormat?.Type, AdditionalProperties = options };
        });
        return SpeechEvents(turns, headers, request.IncludeRawChunks == true, ct);
    }

    private async IAsyncEnumerable<StreamingSpeechPart> SpeechEvents(IEnumerable<AudioSpeechRequest> requests,
        IReadOnlyDictionary<string, string> headers, bool includeRaw, [EnumeratorCancellation] CancellationToken ct)
    {
        var metadata = new List<JsonElement>();
        foreach (var request in requests)
        {
            var result = await SpeechAsync(request, headers, ct);
            if (metadata.Count == 0) yield return new SpeechStreamStartPart();
            metadata.Add(result.Metadata);
            if (includeRaw) yield return new SpeechRawPart { RawValue = result.Metadata };
            yield return new SpeechAudioPart { Audio = result.Base64, AudioFormat = new() { Type = result.Mime },
                ProviderMetadata = NativeMediaOptions.Metadata(Id, result.Metadata) };
        }
        yield return new SpeechFinishPart { ProviderMetadata = metadata.Count == 1 ? NativeMediaOptions.Metadata(Id, metadata[0])
            : NativeMediaOptions.Metadata(Id, new { results = metadata }) };
    }

    private async Task<(string Base64, string Mime, JsonElement Metadata)> SpeechAsync(AudioSpeechRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Input) || string.IsNullOrWhiteSpace(request.Model) || !IsSpeechModel(request.Model))
            throw new ProviderRequestException("HeyGen speech requires a voice model and text.");
        var body = NativeMediaOptions.Read(Id, request.AdditionalProperties, Controls);
        var inputType = (ReadString(body.GetValueOrDefault("input_type")) ?? ReadString(body.GetValueOrDefault("inputType")))?.Trim().ToLowerInvariant()
            ?? (request.Input.TrimStart().StartsWith("<speak", StringComparison.OrdinalIgnoreCase) ? "ssml" : "text");
        if (inputType is not ("text" or "ssml")) throw new ProviderRequestException("HeyGen input_type must be text or ssml.");
        body.Remove("inputType");
        NativeMediaOptions.Set(body, "input_type", inputType);
        NativeMediaOptions.Set(body, "voice_id", request.Model);
        NativeMediaOptions.Set(body, "text", request.Input);
        if (request.Speed is { } speed)
        {
            if (speed is < .5f or > 2f) throw new ProviderRequestException("HeyGen speech speed must be between 0.5 and 2.0.");
            NativeMediaOptions.Set(body, "speed", speed);
        }
        var key = RequiredKey(credentials, Id);
        var (root, responseHeaders) = await SendAsync(HttpMethod.Post, "v3/voices/speech", body, key, headers, ct);
        var url = FirstString(Data(root), "audio_url", "audioUrl", "url") ?? throw new JsonException("HeyGen returned no speech audio URL.");
        var (base64, mime) = await DownloadAsync(url, GuessMime(url, "audio/mpeg"), ct);
        var metadata = NativeMediaOptions.SafeResult(JsonSerializer.SerializeToElement(new { raw = root, headers = responseHeaders }, Json), key, url);
        return (base64, mime, metadata);
    }
}
