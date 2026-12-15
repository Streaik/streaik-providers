using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Noiz;

public static class NoizRegistration
{
    public static IServiceCollection AddNoiz(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, NoizProvider.Id, "https://noiz.ai/v1/");
        return services.AddProvider<NoizProvider>(NoizProvider.Id);
    }
}

internal sealed partial class NoizProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IStreamingSpeechProvider, IChatAudioRoutingProvider, ITranscriptionProvider, INativeAudioTranscriptionProvider
{
    internal const string Id = "noiz";
    private const string Speech = "text-to-speech", Guest = "guest-text-to-speech", Sound = "text-to-sound", Transcription = "speech-to-text";

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        yield return Model(Guest, "speech", "Noiz guest TTS (no API key required; IP-based quota).");
        var key = credentials.GetApiKey(Id);
        if (string.IsNullOrWhiteSpace(key)) yield break;

        yield return Model(Speech, "speech", "Noiz base TTS model.");
        yield return Model(Sound, "speech", "Noiz text-to-sound generation.");
        yield return Model(Transcription, "transcription", "Noiz multilingual speech-to-text.");
        using var client = clients.CreateClient(Id);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        const int pageSize = 100, maxPages = 100;
        foreach (var voiceType in new[] { "custom", "built-in" })
        {
            for (var page = 0; page < maxPages; page++)
            {
                var skip = page * pageSize;
                var raw = await NativeHttp.GetAsync<JsonElement>(client, $"voices?voice_type={voiceType}&skip={skip}&limit={pageSize}",
                    headers => Authorize(headers, key), ct);
                var data = Data(raw);
                var voices = Property(data, "voices");
                if (voices.ValueKind != JsonValueKind.Array) throw new JsonException("Noiz returned no voices array.");
                foreach (var voice in voices.EnumerateArray())
                {
                    var voiceId = String(voice, "voice_id")?.Trim();
                    if (!ValidSegment(voiceId) || !seen.Add(voiceId!)) continue;
                    var type = String(voice, "voice_type") ?? voiceType;
                    var name = String(voice, "display_name") ?? voiceId;
                    var model = Model($"{Speech}/{voiceId}", "speech", $"Noiz voice '{voiceId}' ({type}).");
                    model.Name = $"{Speech} {name} ({type})";
                    model.Tags = new[] { "voice", type }.Concat((String(voice, "labels") ?? "")
                        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    yield return model;
                }
                if (voices.GetArrayLength() == 0 || Property(data, "total_count") is not { ValueKind: JsonValueKind.Number } total
                    || !total.TryGetInt32(out var count) || skip + pageSize >= count) break;
            }
        }
    }

    private static Model Model(string id, string type, string description)
        => new() { Id = id, Type = type, OwnedBy = "Noiz", Name = id, Description = description };

    public bool IsSpeechModel(string model) => model.Equals(Guest, StringComparison.OrdinalIgnoreCase) || model.Equals(Sound, StringComparison.OrdinalIgnoreCase)
        || model.Equals(Speech, StringComparison.OrdinalIgnoreCase) || VoiceFromModel(model) is not null;

    public bool IsTranscriptionModel(string model) => model.Equals(Transcription, StringComparison.OrdinalIgnoreCase);

    private static string? VoiceFromModel(string model)
        => model.StartsWith(Speech + "/", StringComparison.OrdinalIgnoreCase) && ValidSegment(model[(Speech.Length + 1)..])
            ? model[(Speech.Length + 1)..] : null;

    private static bool ValidSegment(string? value) => value is { Length: > 0 and <= 256 } and not ("." or "..")
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    // Noiz uses the key as the full Authorization value, without a Bearer prefix.
    private static void Authorize(HttpRequestHeaders headers, string? key)
    {
        if (key is not null) headers.TryAddWithoutValidation("Authorization", key);
    }

    private static JsonElement Data(JsonElement raw)
    {
        if (Property(raw, "code") is { ValueKind: JsonValueKind.Number } code && (!code.TryGetInt32(out var value) || value is not (0 or 200)))
            throw new JsonException("Noiz reported an unsuccessful request.");
        var data = Property(raw, "data");
        return data.ValueKind == JsonValueKind.Object ? data : throw new JsonException("Noiz returned no data object.");
    }

    private static void AddNativeFields(MultipartFormDataContent form, Dictionary<string, JsonElement> fields)
    {
        foreach (var (name, value) in fields)
            form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);
    }
}
