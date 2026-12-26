using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class LyravoxRegistration
{
    public static IServiceCollection AddLyravox(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, LyravoxProvider.Id, "https://lyravox.app/api/v1/");
        return services.AddProvider<LyravoxProvider>(LyravoxProvider.Id);
    }
}

internal sealed class LyravoxProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, ISpeechProvider, IChatAudioRoutingProvider
{
    internal const string Id = "lyravox";
    internal const decimal PricePerMillionCharacters = 30m;
    private const string DefaultAlias = "lyravox-tts";
    private const string DefaultModel = "lyravox-tts-v2";
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase)
        { "input", "model", "text", "stream", "stream_format", "wait", "style", "response_format", "instructions", "speed" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var auth = NativeHttp.Bearer(key);
        var catalog = await NativeHttp.GetAsync<JsonElement>(client, "models", auth, ct);
        var models = new Dictionary<string, Model>(StringComparer.Ordinal);
        foreach (var row in Array(Property(catalog, "data")))
        {
            if (String(row, "id") is not { Length: > 0 } id || !IsSpeechModel(id)) continue;
            models.TryAdd(id, new() { Id = id, Type = "speech", Name = id, OwnedBy = Id, Created = ProviderModelJson.ReadCreated(row) });
        }
        if (models.ContainsKey(DefaultModel)) models.Remove(DefaultAlias);
        foreach (var model in models.Values) yield return model;
        if (models.Count == 0) yield break;

        JsonElement voices;
        try { voices = await NativeHttp.GetAsync<JsonElement>(client, "voices", auth, ct); }
        catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
        { yield break; }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in Array(Property(voices, "voices")))
        {
            if (String(row, "id") is not { } voice || !VoiceId(voice) || !seen.Add(voice) || voice.Contains(key, StringComparison.Ordinal)) continue;
            var safe = NativeMediaOptions.SafeResult(row, key);
            var name = String(safe, "name") ?? voice;
            if (String(safe, "language") is { Length: > 0 } language) name += $" ({language})";
            foreach (var model in models.Values)
                yield return new() { Id = $"{model.Id}/{voice}", Name = $"{model.Name} · {name}", Type = model.Type,
                    OwnedBy = model.OwnedBy, Description = String(safe, "description"), Created = model.Created, Tags = ["voice"] };
        }
    }

    public bool IsSpeechModel(string model) => model.Split('/', 2)[0] is { } id && id.StartsWith("lyravox-tts", StringComparison.Ordinal)
        && (id == model || VoiceId(model[(id.Length + 1)..]));
    public bool IsTranscriptionModel(string model) => false;

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("Speech requires text input.");
        if (request.StreamFormat is not (null or "" or "audio")) throw new ProviderRequestException("Lyravox returns a complete MP3.", 422);
        var body = NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechControls, legacyMetadata: true);
        var parts = request.Model.Split('/', 2);
        NativeMediaOptions.Set(body, "model", parts[0]);
        NativeMediaOptions.Set(body, "input", request.Input);
        if (parts.Length == 2 && VoiceId(parts[1])) NativeMediaOptions.Set(body, "voice", parts[1]);
        else if (!string.IsNullOrWhiteSpace(request.Voice)) NativeMediaOptions.Set(body, "voice", request.Voice);
        if (request.ResponseFormat is not (null or "" or "mp3" or "audio/mpeg"))
            throw new ProviderRequestException("Lyravox returns MP3 audio.", 422);

        using var client = clients.CreateClient(Id);
        using var outbound = NativeHttp.Post("audio/speech", body, NativeHttp.Bearer(RequiredKey(credentials, Id)), headers, Json, "audio/mpeg");
        using var upstream = await NativeHttp.SendAsync(client, outbound, ct, errorCode: InferenceAPIsProvider.ErrorCode);
        if (upstream.Content.Headers.ContentType?.MediaType is not ("audio/mpeg" or "audio/mp3" or "application/octet-stream") || upstream.Content.Headers.ContentLength == 0)
            throw new IOException("Lyravox did not return MP3 audio.");
        upstream.Content.Headers.ContentType = new("audio/mpeg");

        // Do not infer the meter for tagged or non-ASCII text where the upstream counting rules are unspecified.
        int? count = request.Input.All(c => c is >= ' ' and <= '~' and not ('[' or ']')) ? request.Input.Length : null;
        var cost = count * PricePerMillionCharacters / 1_000_000m;
        var content = upstream.Content;
        upstream.Content = null;
        return new SpeechProviderResponse(content, ReportedProviderCost.Attach(count is { } n
            ? NativeMediaOptions.Metadata(Id, new { usage = new { input_characters = n } }) : null, cost));
    }

    internal static bool VoiceId(string id) => id is { Length: > 0 and <= 256 } && id is not ("." or "..")
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
}
