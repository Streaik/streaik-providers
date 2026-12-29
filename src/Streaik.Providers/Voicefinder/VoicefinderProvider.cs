using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class VoicefinderRegistration
{
    public static IServiceCollection AddVoicefinder(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, VoicefinderProvider.Id, (_, client) =>
        {
            client.BaseAddress = new("https://api.voicefinder.io/v1/");
            client.Timeout = TimeSpan.FromMinutes(6);
        });
        return services.AddProvider<VoicefinderProvider>(VoicefinderProvider.Id);
    }
}

internal sealed class VoicefinderProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, ISpeechProvider, IChatAudioRoutingProvider
{
    internal const string Id = "voicefinder";
    private const string Voyager = "voyager-1";
    private static readonly string[] GenerationHeaders = ["x-request-id", "x-character-count", "x-audio-duration-s",
        "x-watermarked", "x-c2pa-signed", "x-output-format", "x-model-id", "x-model-id-warning", "x-language",
        "x-language-warning", "x-speed", "x-speed-warning", "x-direction-status", "x-direction-applied", "x-direction-warning",
        "x-direction-adornments", "x-sfx-applied", "x-emotion-intensity", "x-emotion-intensity-fallback", "x-ignored-parameters",
        "request-id", "history-item-id", "character-cost"];

    public bool IsSpeechModel(string model) => model == Voyager || model.StartsWith(Voyager + "/", StringComparison.Ordinal);
    public bool IsTranscriptionModel(string model) => false;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        Task<JsonElement> Get(string path) => NativeHttp.GetAsync<JsonElement>(client, path, h => h.Add("x-api-key", key), ct);
        var models = await Get("models");
        var model = Array(Property(models, "models")).FirstOrDefault(m => String(m, "model_id") == Voyager
            && Property(m, "can_do_text_to_speech").ValueKind == JsonValueKind.True);
        if (model.ValueKind == JsonValueKind.Undefined) yield break;
        yield return new() { Id = Voyager, Type = "speech", Name = String(model, "name") ?? Voyager,
            Description = String(model, "description"), OwnedBy = "Voicefinder" };

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        var path = "voices";
        for (var page = 0; page < 100; page++)
        {
            var result = await Get(path);
            foreach (var voice in Array(Property(result, "voices")))
            {
                var id = String(voice, "voice_id");
                if (String(voice, "category") == "cloned" || !NativeVideoMedia.ValidId(id) || !seen.Add(id!)) continue;
                var languages = Array(Property(voice, "languages")).Select(x => x.ToString());
                var styles = Array(Property(voice, "styles")).Select(s => $"{String(s, "name")} ({String(s, "style_id")})");
                var description = new[] { String(voice, "language"), string.Join(", ", languages), String(voice, "gender"),
                    String(voice, "age_range"), string.Join(", ", styles) };
                yield return new() { Id = $"{Voyager}/{id}", Type = "speech", Tags = ["voice"], OwnedBy = "Voicefinder",
                    Name = String(voice, "name") ?? id!, Description = string.Join(" · ", description.Where(s => !string.IsNullOrWhiteSpace(s))) };
            }
            if (Property(result, "has_more").ValueKind != JsonValueKind.True) yield break;
            if (String(result, "next_page_token") is not { Length: > 0 } token || !cursors.Add(token))
                throw new JsonException("Invalid Voicefinder voice cursor.");
            path = "voices?next_page_token=" + Uri.EscapeDataString(token);
        }
        throw new JsonException("Voicefinder discovery exceeded the page limit.");
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model) || string.IsNullOrWhiteSpace(request.Input))
            throw new ProviderRequestException("Voicefinder requires Voyager 1 and text input.");
        var body = HttpSpeechMedia.SpeechPayload(Id, request);
        var voice = request.Model == Voyager ? body["voice"]?.GetValue<string>() ?? body["voice_id"]?.GetValue<string>()
            : request.Model[(Voyager.Length + 1)..];
        if (!NativeVideoMedia.ValidId(voice)) throw new ProviderRequestException("Select a Voicefinder voice ID.");
        body["output_format"] ??= body["response_format"]?.DeepClone();
        if (body["output_format"] is null) body.Remove("output_format");
        if (body["instructions"] is { } instructions && body["instruct"] is null && body["direction"] is null)
            body["direction"] = instructions.DeepClone();
        if (body["speed"] is { } speed)
        {
            body["voice_settings"] ??= new JsonObject();
            if (body["voice_settings"] is not JsonObject settings) throw new ProviderRequestException("Invalid voice_settings.");
            settings["speed"] ??= speed.DeepClone();
        }
        foreach (var field in new[] { "model", "input", "voice", "voice_id", "response_format", "instructions", "speed", "stream" }) body.Remove(field);
        body["text"] = request.Input;
        body["model_id"] = Voyager;
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var outbound = new HttpRequestMessage(HttpMethod.Post, $"text-to-speech/{Uri.EscapeDataString(voice!)}")
            { Content = JsonContent.Create(body, options: Json) };
        outbound.Headers.Add("x-api-key", key);
        NativeHttp.ApplyHeaders(outbound, headers);
        using var response = await NativeHttp.SendAsync(client, outbound, ct, errorCode: e => String(Property(e, "detail"), "code"));
        // An MP3 request may return a signed WAV. Never convert or wrap the upstream content.
        if (response.Content.Headers.ContentType?.MediaType is not ("audio/wav" or "audio/mpeg"))
            throw new IOException("Expected Voicefinder WAV or MP3 audio.");
        var captured = HttpSpeechAudio.Headers(response, key, GenerationHeaders);
        var counts = new Dictionary<string, object>();
        if (long.TryParse(captured.GetValueOrDefault("x-character-count") ?? captured.GetValueOrDefault("character-cost"),
            NumberStyles.None, CultureInfo.InvariantCulture, out var characters)) counts["character_count"] = characters;
        if (double.TryParse(captured.GetValueOrDefault("x-audio-duration-s"), NumberStyles.Float, CultureInfo.InvariantCulture, out var duration)
            && duration >= 0 && double.IsFinite(duration)) counts["audio_duration_s"] = duration;
        return HttpSpeechMedia.BinarySpeech(response, captured, NativeMediaOptions.Metadata(Id, new { voice_id = voice, headers = captured }),
            counts.Count == 0 ? null : JsonSerializer.SerializeToElement(counts));
    }
}
