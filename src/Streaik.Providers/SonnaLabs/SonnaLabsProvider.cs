using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class SonnaLabsRegistration
{
    public static IServiceCollection AddSonnaLabs(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SonnaLabsProvider.Id, "https://api.sonnalabs.app/api/v1/tts/");
        PublicMediaDelivery.AddClient(services, SonnaLabsProvider.Delivery);
        return services.AddProvider<SonnaLabsProvider>(SonnaLabsProvider.Id);
    }
}

internal sealed class SonnaLabsProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, ISpeechProvider, IChatAudioRoutingProvider
{
    internal const string Id = "sonnalabs", Delivery = Id + "-delivery";
    private const string Dialogue = "eleven-v3/text-to-dialogue";
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
        { "input", "model", "ttsModel", "text", "stream", "stream_format", "url", "endpoint", "token" };

    public bool IsSpeechModel(string model) => model.Split('/', 2)[0] is "eleven-v3" or "eleven-multilingual-v2" or "eleven-flash-v2-5"
        or "heygen-voice" or "heygen-voice-turbo" or "google-neural2" or "google-wavenet";
    public bool IsTranscriptionModel(string model) => false;

    private static string? Family(JsonElement item) => String(item, "provider")?.ToLowerInvariant() switch
    {
        "google cloud" or "google" => "google", "elevenlabs" => "eleven", "heygen" => "heygen", _ => null
    };

    private static bool Compatible(string model, JsonElement voice)
    {
        if (Family(voice) != model.Split('-')[0]) return false;
        // ElevenLabs supported_models is an optimization hint, not a restriction on v3 rendering.
        if (!model.StartsWith("google-", StringComparison.Ordinal)) return true;
        var metadata = Property(voice, "metadata");
        var supported = Array(Property(metadata, "supported_models")).Where(m => m.ValueKind == JsonValueKind.String)
            .Select(m => m.GetString()!.Replace('_', '-').ToLowerInvariant()).ToArray();
        var engine = model[7..];
        if (supported.Length > 0) return supported.Contains(model) || supported.Contains(engine);
        var native = String(metadata, "voice_id") ?? String(voice, "voice_id") ?? String(voice, "id")!;
        return !native.Contains(engine == "neural2" ? "-Wavenet-" : "-Neural2-", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<JsonElement[]> Voices(HttpClient client, string key, CancellationToken ct)
    {
        var data = await NativeHttp.GetAsync<JsonElement>(client, "voices?include=heygen", NativeHttp.Bearer(key), ct);
        return Array(Property(data, "voices")).Where(v => String(v, "id") is { Length: > 0 } id && NativeVideoMedia.ValidId(id)
            && Family(v) is not null).DistinctBy(v => String(v, "id")).ToArray();
    }

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var key = credentials.GetApiKey(Id);
        if (string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var data = await NativeHttp.GetAsync<JsonElement>(client, "models", NativeHttp.Bearer(key), ct);
        var voices = await Voices(client, key, ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in Array(Property(data, "models")))
        {
            if (String(row, "id") is not { } model || !IsSpeechModel(model) || model.Contains('/') || Family(row) != model.Split('-')[0] || !seen.Add(model)) continue;
            var name = String(row, "name") ?? model;
            yield return new() { Id = model, Name = name, Type = "speech", OwnedBy = Id, Description = String(row, "description") };
            if (model == "eleven-v3") yield return new() { Id = Dialogue, Name = name + " Dialogue", Type = "speech", OwnedBy = Id };
            foreach (var voice in voices.Where(v => Compatible(model, v)))
            {
                var id = String(voice, "id");
                yield return new() { Id = $"{model}/{id}", Name = $"{name} · {String(voice, "name") ?? id}", Type = "speech",
                    OwnedBy = Id, Tags = ["voice"], Description = string.Join(" · ", new[] { "language", "accent", "gender", "category" }
                        .Select(field => String(voice, field)).OfType<string>()) };
            }
        }
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("Unsupported SonnaLabs speech model.");
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var parts = request.Model.Split('/', 2);
        var model = parts[0];
        var fields = ToObject(NativeMediaOptions.Read(Id, request.AdditionalProperties, Reserved));
        var dialogue = request.Model == Dialogue;
        var format = Option("response_format") ?? request.ResponseFormat;
        string? Option(string name) => fields[name] is null ? null
            : fields[name] is JsonValue scalar && scalar.TryGetValue<string>(out var value) ? value
            : throw new ProviderRequestException($"SonnaLabs {name} must be a string.");
        var voices = await Voices(client, key, ct);
        void Check(string? id)
        {
            if (string.IsNullOrWhiteSpace(id) || !voices.Any(v => String(v, "id") == id && Compatible(model, v)))
                throw new ProviderRequestException("Choose a SonnaLabs voice compatible with this model.");
        }

        var body = new JsonObject { ["title"] = fields["title"]?.DeepClone() };
        if (dialogue)
        {
            if ((fields["turns"] ?? fields["inputs"]) is not JsonArray { Count: > 0 } turns)
                throw new ProviderRequestException("SonnaLabs dialogue requires ordered turns.");
            var speakers = new HashSet<string>();
            var total = 0;
            var ordered = new JsonArray();
            foreach (var turn in turns)
            {
                if (turn is not JsonObject row || row["text"] is not JsonValue text || !text.TryGetValue<string>(out var line) || string.IsNullOrWhiteSpace(line)
                    || (row["voice"] ?? row["voice_id"]) is not JsonValue voice || !voice.TryGetValue<string>(out var id))
                    throw new ProviderRequestException("Each turn needs text and voice.");
                Check(id);
                speakers.Add(id);
                total += line.Length;
                if (total > 2000 || speakers.Count > 10) throw new ProviderRequestException("Dialogue supports 2,000 characters and 10 voices.");
                ordered.Add(new JsonObject { ["text"] = line, ["voice"] = id });
            }
            body["turns"] = ordered;
            if (format is not null) body["response_format"] = format;
        }
        else
        {
            var preset = parts.ElementAtOrDefault(1);
            var explicitVoice = Option("voice");
            var voice = preset ?? request.Voice ?? explicitVoice;
            if (request.Voice != null && request.Voice != voice || explicitVoice != null && explicitVoice != voice)
                throw new ProviderRequestException("Conflicting SonnaLabs voices.");
            Check(voice);
            var limit = model switch { "eleven-flash-v2-5" => 40000, "eleven-multilingual-v2" => 10000, "google-neural2" or "google-wavenet" => 3000, _ => 5000 };
            if (string.IsNullOrWhiteSpace(request.Input) || request.Input.Length > limit) throw new ProviderRequestException($"Expected 1–{limit} characters.");
            body["text"] = request.Input;
            body["voice"] = voice;
            body["ttsModel"] = model;
            var family = model.Split('-')[0];
            if (family == "heygen") body["language_code"] = (fields["language_code"] ?? fields["language"])?.DeepClone();
            if (family == "google" || family == "eleven" && model != "eleven-v3")
                body["speed"] = fields["speed"]?.DeepClone() ?? JsonValue.Create(request.Speed);
            if (family == "google") body["pitch"] = fields["pitch"]?.DeepClone();
            if (family == "eleven")
            {
                foreach (var field in new[] { "stability", "similarity_boost", "speaker_boost", model == "eleven-multilingual-v2" ? "style_exaggeration" : "language_override" })
                    if (fields[field] is { } value) body[field] = value.DeepClone();
                if (format != null) body["response_format"] = format switch { "mp3" => "mp3_44100_128", "pcm" => "pcm_24000", _ => format };
            }
            else if (format is not (null or "mp3" or "mp3_44100_128")) throw new ProviderRequestException("This voice outputs MP3 only.");
        }
        foreach (var (name, value) in body.ToArray()) if (value is null) body.Remove(name);
        var result = await JsonAsync<JsonElement>(client, HttpMethod.Post, dialogue ? "synthesize-dialogue" : "synthesize",
            JsonContent.Create(body), "Bearer", key, headers, ct);
        var url = String(result, "url");
        if (PublicMediaDelivery.RequirePublicHttpsUri(url).Host != "cdn.sonnalabs.app" || Uri.UnescapeDataString(url!).Contains(key, StringComparison.Ordinal))
            throw new IOException("Untrusted SonnaLabs audio URL.");
        using var delivery = clients.CreateClient(Delivery);
        var fallback = format?.StartsWith("pcm", StringComparison.Ordinal) == true ? "audio/pcm" : "audio/mpeg";
        var (data, mime) = await PublicMediaDelivery.DownloadBytesAsync(delivery, url!, fallback, 64 * 1024 * 1024, ct);
        if (data.Count == 0) throw new IOException("Empty SonnaLabs audio.");
        var content = new ByteArrayContent(data.Array!, data.Offset, data.Count);
        content.Headers.ContentType = new(mime);
        return new SpeechProviderResponse(content, NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeResult(result, key, url)));
    }
}
