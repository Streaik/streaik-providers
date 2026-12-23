using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class TabblyRegistration
{
    public static IServiceCollection AddTabbly(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, TabblyProvider.Id, "https://tts.tabbly.io/v1/");
        return services.AddProvider<TabblyProvider>(TabblyProvider.Id);
    }
}

internal sealed class TabblyProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, ISpeechProvider, IChatAudioRoutingProvider
{
    internal const string Id = "tabbly";
    private const string Engine = "tabbly-tts-1";
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "text", "speed", "instructions", "stream_format" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var auth = NativeHttp.Bearer(key);
        var models = await NativeHttp.GetAsync<JsonElement>(client, "models", auth, ct);
        var data = Property(models, "data");
        if (data.ValueKind != JsonValueKind.Array) throw new JsonException("Tabbly did not return a model list.");
        var engine = data.EnumerateArray().FirstOrDefault(row => String(row, "id") == Engine);
        if (engine.ValueKind == JsonValueKind.Undefined) yield break;
        yield return new() { Id = Engine, Name = String(engine, "name") ?? Engine, Type = "speech", OwnedBy = String(engine, "owned_by") ?? "Tabbly",
            Created = ProviderModelJson.ReadCreated(engine), Description = String(engine, "description") };

        // The voice list may also be public, but request it within the configured deployment's credential scope.
        var listing = await NativeHttp.GetAsync<JsonElement>(client, "voices", auth, ct);
        var voices = Property(listing, "voices");
        if (voices.ValueKind != JsonValueKind.Array) throw new JsonException("Tabbly did not return a voice list.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in voices.EnumerateArray())
        {
            var voice = String(row, "voice_id");
            if (!ValidVoice(voice) || !seen.Add(voice!)) continue;
            var name = String(row, "name") ?? voice!;
            var clone = String(row, "kind") == "clone";
            var languages = Array(Property(row, "languages")).Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString());
            var description = string.Join(" · ", new[] { String(row, "description"), string.Join(", ", languages) }.Where(value => !string.IsNullOrWhiteSpace(value)));
            yield return new() { Id = $"{Engine}/{voice}", Name = clone ? $"{name} (clone)" : name,
                Type = "speech", OwnedBy = clone ? "clone" : "Tabbly", Description = description, Tags = ["voice"] };
        }
    }

    public bool IsSpeechModel(string model) => model == Engine || VoiceFromModel(model) is not null;
    public bool IsTranscriptionModel(string model) => false;

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("Unknown Tabbly speech model.", 404);
        var body = Read(Id, request.AdditionalProperties, Reserved);
        var stream = body.GetValueOrDefault("stream");
        if (request.StreamFormat == "sse" || stream.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.False))
            throw new ProviderRequestException("Tabbly HTTP speech supports audio-file delivery only.", 422);
        if (StringOption(body, "language") is not { Length: > 0 } language || string.IsNullOrWhiteSpace(language))
            throw new ProviderRequestException("Tabbly requires a speech language.", 422);
        var voice = VoiceFromModel(request.Model) ?? request.Voice ?? StringOption(body, "voice");
        if (voice is not null) Set(body, "voice", voice);
        var (format, fallback) = (request.ResponseFormat ?? StringOption(body, "response_format") ?? "wav") switch
        {
            "wav" or "audio/wav" => ("wav", "audio/wav"),
            "pcm" or "pcm16" or "audio/pcm" => ("pcm", "audio/pcm"),
            "mp3" or "audio/mpeg" => ("mp3", "audio/mpeg"),
            "opus" or "ogg" or "audio/ogg" => ("opus", "audio/ogg"),
            "flac" or "audio/flac" => ("flac", "audio/flac"),
            _ => throw new ProviderRequestException("Tabbly supports WAV, PCM, MP3, Opus, or FLAC speech.", 422)
        };
        Set(body, "input", request.Input);
        Set(body, "response_format", format);
        Set(body, "stream", false);

        using var client = clients.CreateClient(Id);
        using var message = NativeHttp.Post("audio/speech", body, NativeHttp.Bearer(RequiredKey(credentials, Id)), headers, Json, "audio/*");
        using var response = await NativeHttp.SendAsync(client, message, ct);
        var type = response.Content.Headers.ContentType;
        if (type?.MediaType is null or "application/octet-stream") type = new(fallback);
        if (!type.MediaType!.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)) throw new IOException("Tabbly did not return an audio file.");
        const int limit = 25 * 1024 * 1024;
        if (response.Content.Headers.ContentLength > limit) throw new ProviderRequestException("Tabbly audio exceeds the gateway's size limit.", 413);
        await using var source = await response.Content.ReadAsStreamAsync(ct);
        var bytes = await BoundedBytesAsync(source, limit, ct);
        return new SpeechProviderResponse(new ByteArrayContent(bytes.Array!, bytes.Offset, bytes.Count) { Headers = { ContentType = type } },
            Metadata(Id, new { audioFormat = format, sampleRate = 24000 })) { ResponseHeaders = NativeHttp.SafeResponseMetadataHeaders(response) };
    }

    private static string? VoiceFromModel(string model) => model.StartsWith(Engine + "/", StringComparison.Ordinal)
        && ValidVoice(model[(Engine.Length + 1)..]) ? model[(Engine.Length + 1)..] : null;

    // Keep case and spaces from live built-in/clone IDs. The registration regex does not describe every listed ID.
    private static bool ValidVoice(string? value) => value is { Length: > 0 and <= 256 } && value is not ("." or "..")
        && !string.IsNullOrWhiteSpace(value) && !value.Any(ch => ch is '/' or '\\' || char.IsControl(ch));
}
