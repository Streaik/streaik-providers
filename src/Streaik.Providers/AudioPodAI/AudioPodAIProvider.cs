using System.Globalization;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.AudioPodAI;

public static class AudioPodAIRegistration
{
    /// <param name="services">Provider services.</param>
    /// <param name="allowPrivateClones">Enable only when all callers are authorized to use the configured AudioPod account's private clones.</param>
    public static IServiceCollection AddAudioPodAI(this IServiceCollection services, bool allowPrivateClones = false)
    {
        ProviderServiceCollectionExtensions.AddClient(services, AudioPodAIProvider.Id, "https://api.audiopod.ai/api/v1/");
        PublicMediaDelivery.AddClient(services, AudioPodAIProvider.Assets);
        services.AddSingleton(new AudioPodAISettings(allowPrivateClones));
        return services.AddProvider<AudioPodAIProvider>(AudioPodAIProvider.Id);
    }
}

internal sealed record AudioPodAISettings(bool AllowPrivateClones);

internal sealed partial class AudioPodAIProvider(IHttpClientFactory clients, IProviderCredentials credentials, AudioPodAISettings settings)
    : IModelListingProvider, IChatAudioRoutingProvider, INativeAudioSpeechProvider, ISpeechProvider, IRawAudioTranscriptionProvider, ITranscriptionProvider
{
    internal const string Id = "audiopodai";
    internal const string Assets = Id + "-assets";
    private const string KeyHeader = "X-API-Key";
    private const string VoiceDefault = "tts";
    private static readonly IReadOnlyDictionary<string, string> NoHeaders = new Dictionary<string, string>();

    public bool IsSpeechModel(string model) => !IsTranscriptionModel(model);
    public bool IsTranscriptionModel(string model) => model is "standard" or "premium" or "premium-diarized";

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { Length: > 0 } key || string.IsNullOrWhiteSpace(key)) yield break;
        yield return Describe("standard", "Transcription · Standard", "transcription");
        yield return Describe("premium", "Transcription · Premium", "transcription");
        yield return Describe("premium-diarized", "Transcription · Premium + speaker labels", "transcription");
        using var client = clients.CreateClient(Id);
        var catalog = await NativeHttp.GetAsync<JsonElement>(client, "voice/tts-engines", _ => { }, ct);
        if (Property(catalog, "engines").ValueKind != JsonValueKind.Array) throw new JsonException("Invalid AudioPod engine catalog.");
        var defaultEngine = String(catalog, "default_engine");
        var engines = Array(Property(catalog, "engines")).Where(engine => ValidSegment(String(engine, "id")))
            .OrderByDescending(engine => String(engine, "id") == defaultEngine)
            .DistinctBy(engine => String(engine, "id"))
            .ToDictionary(engine => String(engine, "id")!, engine => String(engine, "label") ?? String(engine, "id")!, StringComparer.Ordinal);
        yield return Describe(VoiceDefault, "Speech · Voice default", "speech");
        foreach (var (id, label) in engines)
            if (id != VoiceDefault && !IsTranscriptionModel(id)) yield return Describe(id, label, "speech");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var voice in VoicesAsync(client, key, ct))
        {
            var label = String(voice.Body, "display_name") ?? String(voice.Body, "name") ?? voice.Id;
            if (seen.Add($"{VoiceDefault}/{voice.Id}")) yield return VoiceModel(VoiceDefault, label, voice);
            foreach (var engine in Array(Property(voice.Body, "engines")))
                if (engine.ValueKind == JsonValueKind.String && engines.TryGetValue(engine.GetString()!, out var engineLabel)
                    && seen.Add($"{engine.GetString()}/{voice.Id}"))
                    yield return VoiceModel(engine.GetString()!, $"{engineLabel} · {label}", voice);
        }
    }

    private static Model Describe(string id, string label, string type) => new() { Id = id, Name = label, Type = type, OwnedBy = Id };

    private static Model VoiceModel(string engine, string label, Voice voice) => new()
    {
        Id = $"{engine}/{voice.Id}", Name = label, Type = "speech", OwnedBy = Id,
        Tags = ["voice"], Description = String(voice.Body, "description")
    };

    private sealed record Voice(string Id, JsonElement Body);
    private static bool ValidSegment(string? value) => value is { Length: > 0 and <= 256 } && value is not ("." or "..")
        && !string.IsNullOrWhiteSpace(value) && !value.Any(c => char.IsControl(c) || c is '/' or '\\');

    private async IAsyncEnumerable<Voice> VoicesAsync(HttpClient client, string key, [EnumeratorCancellation] CancellationToken ct)
    {
        const int pageSize = 50;
        var queries = settings.AllowPrivateClones
            ? new[] { "include_public=true&is_public=true", "voice_type=CUSTOM&is_public=false" }
            : ["include_public=true&is_public=true"];
        foreach (var query in queries)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var skip = 0; skip < 50_000; skip += pageSize)
            {
                var path = FormattableString.Invariant($"voice/voice-profiles?{query}&skip={skip}&limit={pageSize}");
                var page = await NativeHttp.GetAsync<JsonElement>(client, path, Auth(key), ct);
                if (Property(page, "voices") is not { ValueKind: JsonValueKind.Array } voices
                    || Property(page, "hasMore") is not { ValueKind: JsonValueKind.True or JsonValueKind.False } more)
                    throw new JsonException("Invalid AudioPod voice page.");
                var fresh = false;
                foreach (var voice in Array(voices))
                {
                    if (!settings.AllowPrivateClones && Property(voice, "is_public").ValueKind == JsonValueKind.False) continue;
                    if (VoiceId(voice) is { } id && seen.Add(id))
                    {
                        fresh = true;
                        yield return new(id, voice);
                    }
                }
                if (!more.GetBoolean()) break;
                if (!fresh || skip + pageSize >= 50_000) throw new JsonException("AudioPod voice pagination did not terminate.");
            }
        }
    }

    private static string? VoiceId(JsonElement voice) => new[] { Value(voice, "uuid"), Value(voice, "voice_id"), Value(voice, "id") }
        .FirstOrDefault(ValidSegment);

    private static string? Value(JsonElement item, string name) => Property(item, name) switch
    {
        { ValueKind: JsonValueKind.String } text => text.GetString(),
        { ValueKind: JsonValueKind.Number } number when number.TryGetInt64(out var value) && value >= 0 => value.ToString(CultureInfo.InvariantCulture),
        _ => null
    };

    private static Action<HttpRequestHeaders> Auth(string key) => headers => headers.Add(KeyHeader, key);

    private static async Task<HttpResponseMessage> SubmitAsync(HttpClient client, string key, string path, HttpContent body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = body };
        Auth(key)(request.Headers);
        return await NativeHttp.SendAsync(client, request, ct);
    }

    private static async Task<(InferenceJob.Snapshot Job, string Route)> WaitAsync(HttpClient client, HttpResponseMessage admission,
        string key, string prefix, string suffix, TimeSpan interval, CancellationToken ct)
    {
        var accepted = await NativeHttp.ReadAsync<JsonElement>(admission, Json, ct);
        var id = Value(accepted, "job_id");
        if (!NativeVideoMedia.ValidId(id)) throw new JsonException("Invalid AudioPod job ID.");
        var route = prefix + Uri.EscapeDataString(id!);
        return (await InferenceJob.WaitAsync(client, admission, "AudioPod", key, NoHeaders, route + suffix,
            "completed", interval, ct, KeyHeader, requireStatus: true), route);
    }

    private static async Task<T> WithinJobBudgetAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromMinutes(5));
        try { return await action(budget.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && budget.IsCancellationRequested)
        { throw new ProviderRequestException("AudioPod inference did not complete within five minutes.", 504); }
    }
}
