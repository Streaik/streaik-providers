using System.Globalization;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class KugelAudioProviderRegistration
{
    public static IServiceCollection AddKugelAudio(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, KugelAudioProvider.Id, "https://api.kugelaudio.com/");
        return services.AddProvider<KugelAudioProvider>(KugelAudioProvider.Id);
    }
}

internal sealed class KugelAudioProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IStreamingSpeechProvider, IChatAudioRoutingProvider
{
    internal const string Id = "kugelaudio";
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
        { "model", "model_id", "input", "text", "voice", "response_format", "stream_format" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id))) yield break;
        ct.ThrowIfCancellationRequested();
        await Task.CompletedTask;
        yield return new() { Id = "kugel-3.5", Name = "Kugel 3.5", OwnedBy = "KugelAudio", Type = "speech", Description = "KugelAudio text-to-speech model." };
        yield return new() { Id = "kugel-3", Name = "Kugel 3", OwnedBy = "KugelAudio", Type = "speech", Description = "Previous-generation KugelAudio text-to-speech model." };
    }

    public bool IsSpeechModel(string model) => true;
    public bool IsTranscriptionModel(string model) => false;

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("KugelAudio requires nonempty text.");
        var fields = NativeMediaOptions.Read(Id, request.AdditionalProperties, Reserved);
        var nativeVoice = fields.LastOrDefault(field => field.Key.Equals("voice_id", StringComparison.OrdinalIgnoreCase)).Value;
        var voice = !string.IsNullOrWhiteSpace(request.Voice) ? request.Voice : nativeVoice.ValueKind switch
        {
            JsonValueKind.Number => nativeVoice.GetRawText(), JsonValueKind.String => nativeVoice.GetString(), _ => null
        };
        if (!ulong.TryParse(voice?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var voiceId))
            throw new ProviderRequestException("KugelAudio requires a numeric voice_id in voice or its native options.");
        NativeMediaOptions.Set(fields, "voice_id", voiceId);
        NativeMediaOptions.Set(fields, "model_id", request.Model);
        NativeMediaOptions.Set(fields, "text", request.Input);
        if (!string.IsNullOrWhiteSpace(request.ResponseFormat)) NativeMediaOptions.Set(fields, "output_format", request.ResponseFormat);

        var key = RequiredKey(credentials, Id);
        var eu = key.StartsWith("eu-", StringComparison.OrdinalIgnoreCase);
        if (eu) key = key[3..];
        if (string.IsNullOrWhiteSpace(key)) throw new ProviderCredentialException(Id);
        using var client = clients.CreateClient(Id);
        using var outbound = new HttpRequestMessage(HttpMethod.Post, eu ? "https://api.eu.kugelaudio.com/v1/tts/generate" : "v1/tts/generate")
            { Content = JsonContent.Create(fields, options: Json) };
        outbound.Headers.Authorization = new("Bearer", key);
        outbound.Headers.Accept.ParseAdd("audio/*");
        NativeHttp.ApplyHeaders(outbound, headers);
        using var upstream = await NativeHttp.SendAsync(client, outbound, ct);
        var audio = upstream.Content;
        var mime = audio.Headers.ContentType?.MediaType?.ToLowerInvariant();
        if (mime is not (null or "application/octet-stream") && !mime.StartsWith("audio/", StringComparison.Ordinal)
            || audio.Headers.ContentLength == 0) throw new IOException("KugelAudio did not return audio.");
        var reported = Header(upstream.Headers) ?? Header(audio.Headers);
        var requested = fields.LastOrDefault(field => field.Key.Equals("output_format", StringComparison.OrdinalIgnoreCase)).Value;
        var format = Format(reported ?? (mime?.StartsWith("audio/", StringComparison.Ordinal) == true ? mime : null)
            ?? (requested.ValueKind == JsonValueKind.String ? requested.GetString() : null) ?? "pcm");
        var normalizedMime = format switch
        {
            "pcm" => "audio/pcm", "alaw" or "ulaw" => "audio/basic", "wav" => "audio/wav", "mp3" => "audio/mpeg",
            "ogg" or "opus" => "audio/ogg", "flac" => "audio/flac", "aac" => "audio/aac", _ => mime ?? "application/octet-stream"
        };
        if (reported is not null || mime is null or "application/octet-stream") audio.Headers.ContentType = new(normalizedMime);
        var result = new SpeechProviderResponse(audio, NativeMediaOptions.Metadata(Id, new
        {
            audioFormat = format, reportedAudioFormat = reported, headers = NativeHttp.SafeResponseMetadataHeaders(upstream),
            contentType = audio.Headers.ContentType?.MediaType
        }));
        upstream.Content = null;
        return result;
    }

    private static string? Header(System.Net.Http.Headers.HttpHeaders headers)
        => headers.TryGetValues("X-Audio-Format", out var values) ? values.FirstOrDefault() : null;

    private static string Format(string value) => SpeechWire.Format(value) switch
    {
        var x when x.Contains("alaw", StringComparison.Ordinal) => "alaw",
        var x when x.Contains("ulaw", StringComparison.Ordinal) || x.Contains("g711", StringComparison.Ordinal) || x == "basic" => "ulaw",
        var x when x.Contains("pcm", StringComparison.Ordinal) || x == "l16" => "pcm",
        "wave" => "wav", var x => x
    };
}
