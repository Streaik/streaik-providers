using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class VerbatikProviderRegistration
{
    public static IServiceCollection AddVerbatik(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, "verbatik", "https://app.verbatik.com/api/v1/");
        PublicMediaDelivery.AddClient(services, "verbatik-assets");
        return services.AddProvider<VerbatikProvider>("verbatik");
    }
}

internal sealed class VerbatikProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, ISpeechProvider, IChatAudioRoutingProvider
{
    private const string Id = "verbatik";
    private const string SpeechLite = "verbatik/speech-lite";
    private const string NativeSpeech = "fal-ai/minimax/speech-2.8-turbo";
    private const string NativeMusic = "fal-ai/minimax-music/v2";
    private const int AudioLimit = 20 * 1024 * 1024;
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "text", "input", "prompt", "blocks", "mode", "delivery", "endpoint", "path", "stream", "stream_format",
        "language", "instructions", "response_format", "output_format", "format", "status", "id"
    };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var key = credentials.GetApiKey(Id);
        if (string.IsNullOrWhiteSpace(key)) yield break;
        Model? tts = null;
        await foreach (var model in StaticModelListing.ListAsync(Id, key, ct))
        {
            if (model.Id == "tts") tts = model;
            yield return model;
        }
        if (tts is null) yield break;

        using var client = clients.CreateClient(Id);
        var root = await NativeHttp.GetAsync<JsonElement>(client, "voices/catalog?model=verbatik%2Fspeech-lite", NativeHttp.Bearer(key), ct);
        var voices = root.ValueKind == JsonValueKind.Array ? root
            : new[] { "data", "items", "voices", "results" }.Select(name => Property(root, name)).FirstOrDefault(value => value.ValueKind == JsonValueKind.Array);
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (var voice in Array(voices))
        {
            var voiceId = (ReadString(voice, "id") ?? ReadString(voice, "voice_id") ?? ReadString(voice, "voiceId"))?.Trim();
            if (string.IsNullOrEmpty(voiceId) || voiceId.Contains('/') || !seen.Add(voiceId)) continue;
            var label = String(voice, "label") ?? String(voice, "name") ?? voiceId;
            var gender = String(voice, "gender");
            var language = String(voice, "language_code") ?? String(voice, "languageCode") ?? String(voice, "language");
            var languageName = String(voice, "language_name") ?? String(voice, "languageName") ?? language;
            yield return new Model { Id = $"tts/{voiceId}", OwnedBy = tts.OwnedBy, Type = "speech",
                Name = $"{tts.Name} {label} ({gender ?? "Unknown"}, {languageName ?? "Unknown Language"})",
                Description = $"{tts.Description} Voice: {label}.", Pricing = tts.Pricing,
                Tags = new[] { "voice", language, gender }.OfType<string>().Where(value => !string.IsNullOrWhiteSpace(value)).ToArray() };
        }
    }

    public bool IsSpeechModel(string model) => IsMusic(LocalModel(model)) || SpeechModel(LocalModel(model)) is not null;
    public bool IsTranscriptionModel(string model) => false;

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("Verbatik requires a text input.");
        var model = LocalModel(request.Model);
        var music = IsMusic(model);
        var operation = music ? "generations" : "speech";
        var body = NativeMediaOptions.Read(Id, request.AdditionalProperties, Reserved);
        var fields = music ? MusicPayload(request, body) : SpeechPayload(request, model, body);
        fields["delivery"] = "signed_url";

        using var client = clients.CreateClient(Id);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var token = deadline.Token;
        var auth = NativeHttp.Bearer(RequiredKey(credentials, Id));
        try
        {
            var initial = await NativeHttp.PostAsync<Dictionary<string, object?>, JsonElement>(client, operation, fields, auth, headers, Json, token);
            var (completed, output) = await WaitForOutputAsync(initial, token);
            var url = String(output, "url")!;
            var uri = PublicMediaDelivery.RequirePublicHttpsUri(url);
            var fallback = String(output, "media_type") ?? String(output, "mediaType");
            if (fallback is null || !fallback.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
                fallback = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() switch
                {
                    ".wav" => "audio/wav", ".ogg" or ".opus" => "audio/ogg", ".flac" => "audio/flac", ".aac" => "audio/aac",
                    ".m4a" => "audio/mp4", ".pcm" => "audio/pcm", _ => "audio/mpeg"
                };
            using var assets = clients.CreateClient("verbatik-assets");
            var (data, mime) = await PublicMediaDelivery.DownloadAsync(assets, url, fallback, AudioLimit, token);
            var audio = new ByteArrayContent(Convert.FromBase64String(data));
            audio.Headers.ContentType = new(mime);
            return new SpeechProviderResponse(audio, NativeMediaOptions.Metadata(Id, completed));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new ProviderRequestException($"Verbatik {operation} timed out.", 504);
        }

        async Task<(JsonElement Completed, JsonElement Output)> WaitForOutputAsync(JsonElement current, CancellationToken cancellationToken)
        {
            var job = ReadString(current, "id");
            while (true)
            {
                var status = String(current, "status")?.ToLowerInvariant();
                if (status is "failed" or "cancelled" or "canceled" || Property(current, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                    throw new ProviderRequestException($"Verbatik {operation} failed.", 502);
                foreach (var output in Array(Property(current, "outputs")))
                    if (String(output, "url") is { Length: > 0 }) return (current, output);
                if (status == "completed") throw new ProviderRequestException($"Verbatik {operation} completed without an audio URL.", 502);
                if (status is not (null or "queued" or "pending" or "processing" or "in_progress" or "running"))
                    throw new ProviderRequestException($"Verbatik returned an unexpected {operation} status.", 502);
                if (string.IsNullOrWhiteSpace(job) || job is "." or "..") throw new ProviderRequestException($"Verbatik {operation} did not return a job ID.", 502);
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
                current = await NativeHttp.GetAsync<JsonElement>(client, $"{operation}/{Uri.EscapeDataString(job)}", auth, cancellationToken);
            }
        }
    }

    private static Dictionary<string, object?> SpeechPayload(AudioSpeechRequest request, string model, Dictionary<string, JsonElement> raw)
    {
        var nativeModel = SpeechModel(model) ?? throw new ProviderRequestException("Unsupported Verbatik speech model.");
        var slash = model.IndexOf('/');
        var voiceId = nativeModel == SpeechLite && slash >= 0 ? model[(slash + 1)..] : null;
        if (voiceId?.Contains('/') == true) throw new ProviderRequestException("Verbatik voice IDs cannot contain '/'.");
        var voice = !string.IsNullOrWhiteSpace(voiceId) ? voiceId
            : !string.IsNullOrWhiteSpace(request.Voice) ? request.Voice : ReadString(raw, "voice");
        var settings = TakeObject(raw, "settings");
        var speed = request.Speed ?? Number(raw, "speed");
        var volume = Number(raw, "volume");
        if (request.Speed is not null) settings["speed"] = request.Speed.Value;
        else if (speed is not null) settings.TryAdd("speed", speed.Value);
        if (volume is not null) settings.TryAdd("volume", volume.Value);
        if (speed is < 0.5 or > 2 || Number(settings, "speed") is < 0.5 or > 2)
            throw new ProviderRequestException("Verbatik speed must be between 0.5 and 2.0.");
        if (volume is < 0.1 or > 10 || Number(settings, "volume") is < 0.1 or > 10)
            throw new ProviderRequestException("Verbatik volume must be between 0.1 and 10.0.");
        foreach (var name in new[] { "voice", "speed", "volume" }) raw.Remove(name);
        var body = raw.ToDictionary(p => p.Key, p => (object?)p.Value);
        body["model"] = nativeModel;
        body["blocks"] = new[] { new { text = request.Input, voice = string.IsNullOrWhiteSpace(voice) ? null : voice } };
        if (settings.Count > 0) body["settings"] = settings;
        return body;
    }

    private static Dictionary<string, object?> MusicPayload(AudioSpeechRequest request, Dictionary<string, JsonElement> raw)
    {
        var parameters = TakeObject(raw, "parameters");
        if (raw.Remove("lyrics", out var lyrics)) parameters.TryAdd("lyrics", lyrics);
        if (!string.IsNullOrWhiteSpace(request.Instructions)) parameters["lyrics"] = request.Instructions;
        var body = raw.ToDictionary(p => p.Key, p => (object?)p.Value);
        body["mode"] = "audio";
        body["model"] = NativeMusic;
        body["prompt"] = request.Input;
        if (parameters.Count > 0) body["parameters"] = parameters;
        return body;
    }

    private static Dictionary<string, object?> TakeObject(Dictionary<string, JsonElement> raw, string key)
    {
        if (!raw.Remove(key, out var value)) return [];
        if (value.ValueKind != JsonValueKind.Object) throw new ProviderRequestException($"Verbatik {key} must be an object.");
        return value.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value);
    }

    private static double? Number<T>(Dictionary<string, T> source, string name) => source.GetValueOrDefault(name) switch
    {
        JsonElement { ValueKind: JsonValueKind.Number } value when value.TryGetDouble(out var number) => number,
        double number => number,
        null or JsonElement { ValueKind: JsonValueKind.Undefined or JsonValueKind.Null } => null,
        _ => throw new ProviderRequestException($"Verbatik {name} must be a number.")
    };

    private static string? ReadString(Dictionary<string, JsonElement> raw, string key)
        => raw.TryGetValue(key, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;

    private static string? ReadString(JsonElement item, string key) => Property(item, key) switch
    {
        { ValueKind: JsonValueKind.String } value => value.GetString(),
        { ValueKind: JsonValueKind.Number } value => value.GetRawText(),
        _ => null
    };

    private static bool IsMusic(string model) => model.Equals("text-to-music", StringComparison.OrdinalIgnoreCase)
        || model.Equals(NativeMusic, StringComparison.OrdinalIgnoreCase);

    private static string? SpeechModel(string model) => model.Equals(NativeSpeech, StringComparison.OrdinalIgnoreCase) ? NativeSpeech
        : model.Equals("tts", StringComparison.OrdinalIgnoreCase) || model.Equals("speech-lite", StringComparison.OrdinalIgnoreCase)
            || model.StartsWith("tts/", StringComparison.OrdinalIgnoreCase) || model.StartsWith("speech-lite/", StringComparison.OrdinalIgnoreCase) ? SpeechLite : null;

    private static string LocalModel(string model)
        => model.StartsWith(Id + "/", StringComparison.OrdinalIgnoreCase) ? model[(Id.Length + 1)..] : model;
}
