using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;

namespace Streaik.Providers.Azure;

internal sealed class AzureSpeech(IHttpClientFactory clients, AzureSpeechOptions options) :
    ISpeechProvider, ITranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string SynthesisModel = "text-to-speech";
    internal const string TranscriptionModel = "speech-to-text";
    private const int MaxAudioBytes = 25 * 1024 * 1024;

    public bool IsSpeechModel(string model) => model == SynthesisModel;
    public bool IsTranscriptionModel(string model) => model == TranscriptionModel;

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("Unknown Azure speech model.", 404);
        if (string.IsNullOrWhiteSpace(request.Input) || request.Input.Length > 10_000)
            throw new ProviderRequestException("Azure speech requires 1 to 10,000 input characters.");
        if (!string.IsNullOrWhiteSpace(request.Instructions)) throw new ProviderRequestException("Azure speech does not accept instructions.");
        var (format, mediaType) = request.ResponseFormat?.ToLowerInvariant() switch
        {
            null or "wav" => ("riff-24khz-16bit-mono-pcm", "audio/wav"),
            "mp3" => ("audio-24khz-48kbitrate-mono-mp3", "audio/mpeg"),
            "opus" => ("ogg-24khz-16bit-mono-opus", "audio/ogg"),
            "pcm" => ("raw-24khz-16bit-mono-pcm", "audio/pcm"),
            _ => throw new ProviderRequestException("Azure speech supports wav, mp3, opus and pcm output.")
        };
        var configuredVoice = request.Voice ?? options.DefaultVoice;
        var voice = configuredVoice ?? "en-US-AvaMultilingualNeural";
        var locale = Setting(request.AdditionalProperties, "language") ?? (configuredVoice is null ? null : InferVoiceLocale(voice)) ?? options.DefaultLocale;
        if (!IsLanguageCode(locale) || !IsVoice(voice)) throw new ProviderRequestException("Invalid Azure speech language or voice.");
        if (request.Speed is { } speed && (!double.IsFinite(speed) || speed is < 0.5 or > 2.0))
            throw new ProviderRequestException("Azure speech speed must be between 0.5 and 2.0.");
        XNamespace ssml = "http://www.w3.org/2001/10/synthesis";
        if (request.Input.Any(c => c < 32 && c is not ('\t' or '\n' or '\r')))
            throw new ProviderRequestException("Invalid control character in Azure speech input.");
        string body;
        try
        {
            object text = request.Speed is { } rate
                ? new XElement(ssml + "prosody", new XAttribute("rate", (rate * 100).ToString("0.##", CultureInfo.InvariantCulture) + "%"), request.Input)
                : request.Input;
            if (voice.Contains("Multilingual", StringComparison.OrdinalIgnoreCase))
                text = new XElement(ssml + "lang", new XAttribute(XNamespace.Xml + "lang", locale), text);
            body = new XElement(ssml + "speak", new XAttribute("version", "1.0"), new XAttribute(XNamespace.Xml + "lang", locale),
                new XElement(ssml + "voice", new XAttribute("name", voice), text)).ToString(SaveOptions.DisableFormatting);
        }
        catch (ArgumentException) { throw new ProviderRequestException("Invalid characters in Azure speech input."); }

        using var message = new HttpRequestMessage(HttpMethod.Post, $"https://{options.Region}.tts.speech.microsoft.com/cognitiveservices/v1")
        { Content = new StringContent(body, Encoding.UTF8, "application/ssml+xml") };
        message.Headers.Add("Ocp-Apim-Subscription-Key", options.ApiKey);
        message.Headers.Add("X-Microsoft-OutputFormat", format);
        message.Headers.UserAgent.ParseAdd("Streaik-Gateway");
        using var client = clients.CreateClient(AzureRegistration.Id);
        var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            using (response) throw AzureHttp.Rejected("speech synthesis", response);
        }
        response.Content.Headers.ContentType = new(mediaType);
        return response;
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? requestOptions, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Unknown Azure transcription model.", 404);
        language = string.IsNullOrWhiteSpace(language) ? Setting(requestOptions, "language") ?? options.DefaultLocale : language;
        if (!IsLanguageCode(language)) throw new ProviderRequestException("Invalid Azure transcription language.");
        // The native API may send a neutral MIME type. Identify supported formats without trusting a client path.
        var bytes = await AzureHttp.ReadBoundedAsync(audio, MaxAudioBytes, "Azure transcription audio is too large.", ct);
        if (bytes.Length == 0) throw new ProviderRequestException("Azure transcription requires audio.");
        var extension = mediaType switch
        {
            "audio/wav" or "audio/x-wav" or "audio/wave" => "wav",
            "audio/mpeg" or "audio/mp3" => "mp3",
            "audio/ogg" or "audio/opus" or "application/ogg" => "ogg",
            "audio/flac" or "audio/x-flac" => "flac",
            "audio/mp4" or "audio/m4a" or "audio/x-m4a" => "m4a",
            "audio/webm" or "video/webm" => "webm",
            _ when bytes.AsSpan().StartsWith("RIFF"u8) => "wav",
            _ when bytes.AsSpan().StartsWith("ID3"u8) => "mp3",
            _ when bytes.AsSpan().StartsWith("OggS"u8) => "ogg",
            _ when bytes.AsSpan().StartsWith("fLaC"u8) => "flac",
            _ => throw new ProviderRequestException("Unsupported Azure transcription audio format.", 415)
        };
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(file, "audio", $"audio.{extension}");
        form.Add(new StringContent(JsonSerializer.Serialize(new { locales = new[] { language } }), Encoding.UTF8, "application/json"), "definition");
        using var message = new HttpRequestMessage(HttpMethod.Post,
            $"https://{options.Region}.api.cognitive.microsoft.com/speechtotext/transcriptions:transcribe?api-version=2024-11-15") { Content = form };
        message.Headers.Add("Ocp-Apim-Subscription-Key", options.ApiKey);
        using var client = clients.CreateClient(AzureRegistration.Id);
        using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) throw AzureHttp.Rejected("transcription", response);
        var reply = await response.Content.ReadFromJsonAsync<TranscriptionResult>(ct)
            ?? throw new ProviderRequestException("Azure returned no transcription result.", 502);
        var segments = (reply.Phrases ?? []).Select(x => new TranscriptionSegment
        {
            Text = x.Text ?? "", StartSecond = x.OffsetMilliseconds / 1000d,
            EndSecond = (x.OffsetMilliseconds + x.DurationMilliseconds) / 1000d
        }).ToArray();
        return new TranscriptionResponse
        {
            Text = string.Join(" ", (reply.CombinedPhrases ?? reply.Phrases ?? []).Select(x => x.Text).Where(x => !string.IsNullOrWhiteSpace(x))),
            DurationInSeconds = reply.DurationMilliseconds / 1000d, Language = reply.Phrases?.FirstOrDefault()?.Locale ?? language,
            Segments = segments, Response = new() { Timestamp = DateTime.UtcNow, ModelId = $"{AzureRegistration.Id}/{model}" }
        };
    }

    private sealed record TranscriptionResult(long? DurationMilliseconds, Phrase[]? CombinedPhrases, Phrase[]? Phrases);
    private sealed record Phrase(string? Text, long OffsetMilliseconds, long DurationMilliseconds, string? Locale);
    internal static bool IsLanguageCode(string value) => value.Length is >= 2 and <= 35 && value.Split('-').All(part =>
        part.Length is >= 1 and <= 8 && part.All(char.IsAsciiLetterOrDigit)) && char.IsAsciiLetter(value[0]);
    internal static bool IsVoice(string value) => value.Length is > 0 and <= 128 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    private static string? InferVoiceLocale(string voice) => voice.Split('-') is [var language, var region, _, ..] ? $"{language}-{region}" : null;
    private static string? Setting(IReadOnlyDictionary<string, JsonElement>? settings, string key)
        => settings?.TryGetValue(key, out var value) == true && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
