using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class KittenMLRegistration
{
    public static IServiceCollection AddKittenML(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, KittenMLProvider.Id, (_, client) =>
        {
            client.BaseAddress = new Uri("https://api.kittenml.com/v1/");
            client.Timeout = TimeSpan.FromMinutes(30);
        });
        return services.AddProvider<KittenMLProvider>(KittenMLProvider.Id);
    }
}

internal sealed class KittenMLProvider(IHttpClientFactory clients, IProviderCredentials credentials) : IModelListingProvider,
    IChatAudioRoutingProvider, IStreamingSpeechProvider, IStreamingSpeechEventsProvider, ITranscriptionProvider,
    INativeAudioTranscriptionProvider, IStreamingTranscriptionProvider, IRealtimeTokenProvider
{
    internal const string Id = "kittenml";
    internal const string Asr = "kitten-asr-pro-enhanced";
    private const string Latest = "kitten-tts-2-latest";
    private const string Legacy = "kitten-tts-mini-0.8";
    private static readonly string[] FixedVoices = ["Bella", "Jasper", "Luna", "Bruno", "Rosie", "Hugo", "Kiki", "Leo"];
    private readonly CompatibleTranscriptionEndpoints transcripts = new(clients, credentials, Id, path: "audio/transcriptions",
        batchResponseFormat: "verbose_json", includeResponseMetadata: true, acceptPlainText: true, acceptSubtitles: true,
        sanitizeResponseMetadata: true, legacyMetadata: true, responseHeaders: NativeHttp.SafeResponseMetadataHeaders,
        detectedLanguage: raw => String(raw, "language"), audioSeconds: _ => null, requireStreamSentinel: true,
        transcriptText: raw => String(raw, "text") ?? String(raw, "clean_text"), prepareFields: fields =>
        {
            foreach (var name in fields.Keys.Where(k => k is not ("language" or "response_format")).ToArray()) fields.Remove(name);
        });

    public bool IsSpeechModel(string model) => model.Split('/', 2)[0] is Latest or Legacy or "kitten-tts-2-mini" or "kitten-tts-2-nano" or "kitten-tts-2-pico";
    public bool IsTranscriptionModel(string model) => model == Asr;
    private static string RequireAsr(string model) => model == Asr ? model : throw new ProviderRequestException("Unsupported KittenML transcription model.", 422);

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { Length: > 0 } key) yield break;
        var models = StaticModelListing.Read(Id, ct).ToArray();
        foreach (var model in models) yield return model;
        using var client = clients.CreateClient(Id);
        foreach (var model in models.Where(m => m.Type == "speech"))
        {
            if (model.Id == Legacy)
            {
                foreach (var name in FixedVoices) yield return Voice(name, name, null);
                continue;
            }
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var cursors = new HashSet<string>(StringComparer.Ordinal);
            string? after = null;
            do
            {
                var path = "voices?model=" + Uri.EscapeDataString(model.Id) + (after is null ? "" : "&after=" + Uri.EscapeDataString(after));
                using var request = new HttpRequestMessage(HttpMethod.Get, path);
                NativeHttp.Bearer(key)(request.Headers);
                using var response = await client.SendAsync(request, ct);
                if (response.StatusCode == System.Net.HttpStatusCode.Forbidden) break;
                await NativeHttp.EnsureSuccessAsync(response, request, client.DefaultRequestHeaders, ct);
                var page = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
                if (String(page, "model") is { } listed && listed != model.Id) break;
                foreach (var voice in Array(Property(page, "data")))
                {
                    if (String(voice, "model") is { } engine && engine != model.Id || String(voice, "id") is not { Length: > 0 } id ||
                        model.Id != Latest && String(voice, "type") == "custom" || !seen.Add(id)) continue;
                    yield return Voice(id, String(voice, "name") ?? id, String(voice, "language"));
                }
                after = Property(page, "has_more").ValueKind == JsonValueKind.True ? String(page, "last_custom_id") : null;
            } while (!string.IsNullOrEmpty(after) && cursors.Add(after));

            Model Voice(string id, string name, string? language) => new() { Id = $"{model.Id}/{id}", Name = $"{model.Name} {name}",
                OwnedBy = Id, Type = "speech", Tags = ["voice"], Description = language };
        }
    }

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => transcripts.TranscribeAsync(RequireAsr(model), audio, mediaType, fileName, language, options, headers, ct);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Files.Count != 1 || request.Files.GetFile("file") is not { Length: > 0 and <= 26214400 })
            throw new ProviderRequestException("Provide one nonempty audio file up to 25 MiB.");
        return transcripts.NativeAsync(RequireAsr(model), request, headers, ct);
    }

    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        RequireAsr(request.Model);
        return transcripts.StreamAsync(request, headers, ct);
    }

    private Dictionary<string, JsonElement> Speech(AudioSpeechRequest request, bool events)
    {
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("Unsupported KittenML speech model.", 422);
        if (string.IsNullOrWhiteSpace(request.Input) || request.Input.EnumerateRunes().Count() > 40000)
            throw new ProviderRequestException("KittenML requires 1–40,000 characters.");
        var parts = request.Model.Split('/', 2);
        var model = parts[0];
        var body = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true,
            scopedOverrides: new HashSet<string> { "voice", "speed", "response_format" });
        foreach (var name in body.Keys.ToArray())
            if (name is not ("input" or "voice" or "response_format" or "speed" or "stream") &&
                !(model == Latest && name is "mode" or "temperature" or "top_p" or "top_k" or "min_p" or "max_new_tokens")) body.Remove(name);
        NativeMediaOptions.Set(body, "model", model);
        NativeMediaOptions.Set(body, "stream_format", events ? "sse" : "audio");
        var selected = body.GetValueOrDefault("voice");
        var voice = parts.Length == 2 ? parts[1] : String(selected, "id") ?? (selected.ValueKind == JsonValueKind.String ? selected.GetString() : null);
        if (string.IsNullOrEmpty(voice)) voice = model == Legacy ? "Bella" : "eleanor_en";
        if (model == Legacy && !FixedVoices.Contains(voice)) throw new ProviderRequestException("Unsupported KittenML Mini 0.8 voice.");
        if (voice.StartsWith("voice_", StringComparison.Ordinal))
        {
            if (model != Latest) throw new ProviderRequestException("Saved voices require Kitten TTS 2 Latest.", 422);
            NativeMediaOptions.Set(body, "voice", new { id = voice });
        }
        else NativeMediaOptions.Set(body, "voice", voice);
        if (JsonSerializer.SerializeToUtf8Bytes(body, Json).Length > 256 * 1024) throw new ProviderRequestException("KittenML speech exceeds 256 KiB.", 413);
        return body;
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        using var message = NativeHttp.Post("audio/speech", Speech(request, false), NativeHttp.Bearer(RequiredKey(credentials, Id)), headers, Json, "audio/*");
        return await NativeHttp.SendAsync(client, message, ct);
    }

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => StreamSpeechAsync(new AudioSpeechRequest { Model = request.Model, Input = string.Concat(request.Text.Select(part => part.Text)),
            Speed = request.Speed, Voice = request.Voice, ResponseFormat = request.OutputFormat?.Type,
            AdditionalProperties = request.ProviderOptions?.TryGetValue(Id, out var native) == true ? new() { [Id] = native } : null }, headers, ct);

    public async IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var key = RequiredKey(credentials, Id);
        var body = Speech(request, true);
        using var client = clients.CreateClient(Id);
        using var message = NativeHttp.Post("audio/speech", body, NativeHttp.Bearer(key), headers, Json, "text/event-stream");
        using var response = await NativeHttp.SendAsync(client, message, ct);
        await foreach (var part in CompatibleGatewayAudio.ReadSpeechEventsAsync(response, Id, key, body, ct)) yield return part;
    }

    public async Task<RealtimeTokenResponse> CreateRealtimeTokenAsync(string model, RealtimeTokenRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        RequireAsr(model);
        var payload = new { expires_after = new { anchor = "created_at", seconds = 300 },
            session = new { type = "transcription", model, audio = new { input = new { format = new { type = "audio/pcm", rate = 24000 },
                transcription = new { model }, turn_detection = JsonSerializer.SerializeToElement<object?>(null) } } } };
        using var client = clients.CreateClient(Id);
        var key = RequiredKey(credentials, Id);
        var raw = await NativeHttp.PostAsync<object, JsonElement>(client, "realtime/client_secrets", payload, NativeHttp.Bearer(key), headers, Json, ct);
        var token = RealtimeOptions.Required(raw, "value", key);
        if (!token.StartsWith("ek_", StringComparison.Ordinal) || Property(raw, "expires_at") is not { ValueKind: JsonValueKind.Number } expiry ||
            !expiry.TryGetInt64(out var expires)) throw new JsonException("Invalid KittenML session credential.");
        return new() { Token = token, ExpiresAt = expires, Url = "https://api.kittenml.com/v1/realtime/calls" };
    }
}
