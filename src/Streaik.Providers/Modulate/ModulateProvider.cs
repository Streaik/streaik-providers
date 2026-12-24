using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class ModulateRegistration
{
    public static IServiceCollection AddModulate(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ModulateProvider.Id, "https://platform.modulate.ai/");
        return services.AddProvider<ModulateProvider>(ModulateProvider.Id);
    }
}

internal sealed class ModulateProvider(IHttpClientFactory clients, IProviderCredentials credentials) : IModelListingProvider, ITranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "modulate", Batch = "velma-2-stt-batch";
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "audio", "file", "upload_file", "response_format", "stream", "timestamp_granularities", "timestamp_granularities[]"
    };

    public bool IsSpeechModel(string model) => false;
    public bool IsTranscriptionModel(string model) => model == Batch;
    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct) => StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct);

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Unknown Modulate transcription model.");
        var fields = Read(Id, options, Controls);
        if (!string.IsNullOrWhiteSpace(language)) fields.TryAdd("language", JsonSerializer.SerializeToElement(language));
        var config = ParseConfig(fields.GetValueOrDefault("config"));
        var key = RequiredKey(credentials, Id);
        using var form = new MultipartFormDataContent();
        AddFile(form, "upload_file", audio, mediaType, fileName);
        foreach (var (name, value) in fields)
        {
            if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) continue;
            if (name == "config") form.Add(new StringContent(config.GetRawText(), Encoding.UTF8, "application/json"), name);
            else form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);
        }

        using var client = clients.CreateClient(Id);
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/" + Batch) { Content = form };
        NativeHttp.ApplyHeaders(request, headers);
        request.Headers.Remove("X-API-Key");
        request.Headers.Add("X-API-Key", key);
        using var response = await NativeHttp.SendAsync(client, request, ct, body => String(body, "detail"));
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var text = String(raw, "text") ?? throw new JsonException("Modulate returned no transcript field.");
        var milliseconds = Milliseconds(raw, "duration_ms");
        var utterances = Property(raw, "utterances");
        if (utterances.ValueKind != JsonValueKind.Array) throw new JsonException("Modulate returned no utterance list.");
        var segments = Array(utterances).Select(utterance =>
        {
            var start = Milliseconds(utterance, "start_ms") / 1000d;
            return new TranscriptionSegment
            {
                Text = String(utterance, "text") ?? throw new JsonException("Modulate returned an invalid utterance."),
                StartSecond = start, EndSecond = start + Milliseconds(utterance, "duration_ms") / 1000d
            };
        }).ToArray();
        var languages = Array(utterances).Select(utterance => String(utterance, "language")).OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        var safe = SafeResult(raw, key);
        var metadata = Metadata(Id, safe);
        if (Estimate(milliseconds, fields, config) is { } cost)
            metadata["gateway"] = JsonSerializer.SerializeToElement(new { cost });
        return new()
        {
            Text = text, DurationInSeconds = milliseconds / 1000d, Segments = segments,
            Language = languages is [var detected] ? detected : null, ProviderMetadata = metadata,
            Response = new() { ModelId = model, Timestamp = DateTime.UtcNow, Body = safe, Headers = NativeHttp.SafeResponseMetadataHeaders(response) }
        };
    }

    private static long Milliseconds(JsonElement element, string name)
        => Property(element, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var duration) && duration >= 0
            ? duration : throw new JsonException("Modulate returned invalid timing.");

    private static JsonElement ParseConfig(JsonElement value)
    {
        if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.Object) return value;
        if (value.ValueKind == JsonValueKind.String)
        {
            try
            {
                using var document = JsonDocument.Parse(value.GetString()!);
                if (document.RootElement.ValueKind == JsonValueKind.Object) return document.RootElement.Clone();
            }
            catch (JsonException) { }
        }
        throw new ProviderRequestException("Modulate config must be a JSON object.");
    }

    private static decimal? Estimate(long milliseconds, Dictionary<string, JsonElement> fields, JsonElement config)
    {
        var medical = Flag("medical_domain");
        var deepfake = Flag("deepfake_signal");
        var emotion = Flag("emotion_signal");
        var accent = Flag("accent_signal");
        var tagging = Flag("pii_phi_tagging");
        if (medical != false || deepfake != false || emotion is null || accent is null || tagging is null) return null;
        const decimal baseRate = 0.03m;
        var rate = baseRate + (emotion.Value ? 0.02m : 0) + (accent.Value ? 0.01m : 0) + (tagging.Value ? 0.02m : 0);
        if (Property(config, "custom_terms") is { ValueKind: JsonValueKind.Array } terms && terms.GetArrayLength() > 0) rate += 0.02m;
        // The published call floor is rounded up to 0.001 credit (USD 0.00001 on pay-as-you-go).
        var floor = decimal.Ceiling(10m * rate / 3600m * 100000m) / 100000m;
        return Math.Max(milliseconds * rate / 3600000m, floor);

        bool? Flag(string name)
        {
            var value = fields.TryGetValue(name, out var supplied) && supplied.ValueKind != JsonValueKind.Null ? supplied : Property(config, name);
            return value.ValueKind switch
            {
                JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.False => false,
                JsonValueKind.True => true,
                JsonValueKind.String when bool.TryParse(value.GetString(), out var parsed) => parsed,
                _ => null
            };
        }
    }
}
