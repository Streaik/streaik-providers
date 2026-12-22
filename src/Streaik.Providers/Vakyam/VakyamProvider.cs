using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class VakyamRegistration
{
    public static IServiceCollection AddVakyam(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, VakyamProvider.Id, "https://api.vakyam.ai/v1/");
        return services.AddProvider<VakyamProvider>(VakyamProvider.Id);
    }
}

internal sealed class VakyamProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IStreamingSpeechProvider, IChatAudioRoutingProvider
{
    internal const string Id = "vakyamai";
    private const string Raaga = "raaga-v1";
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "model_id", "input", "text", "response_format", "stream_format", "instructions", "stream" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { Length: > 0 } key) yield break;
        using var client = clients.CreateClient(Id);
        var groups = await NativeHttp.GetAsync<JsonElement>(client, "voices?group_by=language", NativeHttp.Bearer(key), ct);
        if (groups.ValueKind != JsonValueKind.Object) throw new JsonException("Invalid Vakyam voice list.");
        yield return new() { Id = Raaga, Type = "speech", Name = "Raaga v1", OwnedBy = "Vakyam" };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in groups.EnumerateObject())
        foreach (var entry in Array(group.Value))
        {
            if (String(entry, "voice_name") is not { } voice || !ValidSegment(group.Name) || !ValidSegment(voice)) continue;
            var slug = $"{Raaga}/{group.Name}/{voice}";
            if (!seen.Add(slug)) continue;
            yield return new() { Id = slug, Type = "speech", Name = $"{voice} ({group.Name})", OwnedBy = "Vakyam", Tags = ["voice"],
                Description = String(entry, "gender") };
        }
    }

    public bool IsSpeechModel(string model) => Split(model) is not null;
    public bool IsTranscriptionModel(string model) => false;

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SendSpeechAsync(request, false, headers, ct);

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SendSpeechAsync(request, true, headers, ct);

    private async Task<HttpResponseMessage> SendSpeechAsync(AudioSpeechRequest request, bool stream, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var parts = Split(request.Model) ?? throw new ProviderRequestException("Use raaga-v1 or a Raaga voice model.", 422);
        if (string.IsNullOrWhiteSpace(request.Input) || request.Input.EnumerateRunes().Count() > 3000)
            throw new ProviderRequestException("Vakyam requires 1–3,000 Unicode characters.", 422);
        if (!string.IsNullOrEmpty(request.Instructions)) throw new ProviderRequestException("Vakyam does not support speech instructions.", 422);

        var body = Read(Id, request.AdditionalProperties, Controls);
        if (parts.Length > 1) Set(body, "language", parts[1]);
        if (!body.ContainsKey("language")) throw new ProviderRequestException("Vakyam requires a language.", 422);
        if (parts.Length == 3)
        {
            body.Remove("voice_name");
            Set(body, "voice", parts[2]);
        }
        else if (!body.ContainsKey("voice") && !body.ContainsKey("voice_name") && request.Voice is { Length: > 0 } voice)
            Set(body, "voice", voice);
        if (body.ContainsKey("voice") == body.ContainsKey("voice_name"))
            throw new ProviderRequestException("Send either Vakyam voice or voice_name, not both.", 422);
        Set(body, "text", request.Input);
        Set(body, "model_id", Raaga);
        if (!body.ContainsKey("speed") && request.Speed is { } speed) Set(body, "speed", speed);
        if (!body.ContainsKey("output_format") && request.ResponseFormat is { Length: > 0 } requested)
            Set(body, "output_format", requested.ToLowerInvariant() switch { "mpeg" or "audio/mpeg" => "mp3", "audio/wav" => "wav", "audio/pcm" or "pcm16" => "pcm", var other => other });
        var format = body.TryGetValue("output_format", out var output) ? output.ValueKind == JsonValueKind.String ? output.GetString() : null : "mp3";
        if (Mime(format) is null) throw new ProviderRequestException("Vakyam supports MP3, WAV, PCM and mu-law.", 422);
        var sampleRate = body.TryGetValue("sample_rate", out var sample)
            ? sample.ValueKind == JsonValueKind.Number && sample.TryGetInt32(out var hz) ? (int?)hz : null : 24000;

        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var message = NativeHttp.Post(stream ? "tts/stream" : "tts/generate", body, NativeHttp.Bearer(key), headers, Json,
            stream ? "application/octet-stream" : "application/json");
        using var upstream = await NativeHttp.SendAsync(client, message, ct);
        var safe = HttpSpeechAudio.Headers(upstream, key, "X-Characters-Used", "X-Audio-Duration-Seconds");
        if (stream)
        {
            var content = upstream.Content;
            if (content.Headers.ContentType?.MediaType is not "application/octet-stream" && content.Headers.ContentType?.MediaType?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) != true
                || content.Headers.ContentLength == 0) throw new IOException("Vakyam did not return streamed audio.");
            content.Headers.ContentType = new(Mime(format)!);
            return HttpSpeechAudio.Take(upstream, Id, safe, format!, sampleRate);
        }

        var raw = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        if (Property(raw, "audio") is not { ValueKind: JsonValueKind.String } encoded || !encoded.TryGetBytesFromBase64(out var bytes) || bytes.Length == 0
            || String(raw, "format") is not { } actual || Mime(actual) is not { } mime)
            throw new JsonException("Vakyam did not return valid audio.");
        // The audio is already carried separately by the gateway. Retain the rest of the native envelope.
        var metadata = SafeResult(JsonSerializer.SerializeToElement(raw.EnumerateObject().Where(p => p.Name != "audio").ToDictionary(p => p.Name, p => p.Value), Json), key);
        return new SpeechProviderResponse(new ByteArrayContent(bytes) { Headers = { ContentType = new(mime) } },
            Metadata(Id, new { audioFormat = actual, sampleRate, response = metadata, headers = safe })) { ResponseBody = metadata, ResponseHeaders = safe };
    }

    private static string[]? Split(string model) => model.Split('/') is var parts && parts is [Raaga, ..] && parts.Length <= 3 && parts.All(ValidSegment) ? parts : null;
    private static bool ValidSegment(string text) => text.Length is > 0 and <= 128 && !string.IsNullOrWhiteSpace(text)
        && text is not ("." or "..") && !text.Any(c => char.IsControl(c) || c is '/' or '\\' or '?' or '#' or '%');

    private static string? Mime(string? format) => format switch
    {
        "mp3" => "audio/mpeg", "wav" => "audio/wav", "pcm" => "audio/pcm", "mulaw" => "audio/basic", _ => null
    };
}
