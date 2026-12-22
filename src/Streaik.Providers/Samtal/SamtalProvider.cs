using System.Globalization;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class SamtalRegistration
{
    public static IServiceCollection AddSamtal(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SamtalProvider.Id, "https://api.samtal.moln.ai/v1/");
        return services.AddProvider<SamtalProvider>(SamtalProvider.Id);
    }
}

internal sealed class SamtalProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IEmbeddingMetadataProvider, IStreamingSpeechProvider, IChatAudioRoutingProvider
{
    internal const string Id = "samtal";
    private const string DefaultModel = "spectra-v1";
    private const string DefaultFormat = "mp3_44100_128";
    protected override bool AcceptChatOptionEnvelopes => true;

    public bool IsSpeechModel(string model) => model.StartsWith("spectra-", StringComparison.OrdinalIgnoreCase);
    public bool IsTranscriptionModel(string model) => false;

    internal async Task<string?> ResolveModelTypeAsync(string model, CancellationToken ct)
    {
        if (model == "llm") return "language";
        if (IsSpeechModel(model)) return "speech";
        var modelId = model.Split('/', 2)[0];
        var models = await FetchModelsAsync(ApiKey(), ct);
        foreach (var item in ModelItems(models))
            if (String(item, "model_id") == modelId || String(item, "id") == modelId) return ModelType(item);
        return null;
    }

    private static IEnumerable<JsonElement> ModelItems(JsonElement models)
        => Array(models.ValueKind == JsonValueKind.Array ? models : Property(models, "data"));

    private static string? ModelType(JsonElement item)
        => Property(item, "can_do_text_to_speech").ValueKind == JsonValueKind.True ? "speech" : String(item, "type");

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { Length: > 0 } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = CreateClient();
        var models = await FetchModelsAsync(key, ct);
        var seen = new HashSet<string>(StringComparer.Ordinal) { "llm" };
        var speech = new List<string>();
        yield return new() { Id = "llm", Name = "Samtal LLM", Type = "language", OwnedBy = "Samtal",
            Description = "Samtal-tier and EU-tier route to Berget google/gemma-4-31B-it, US-tier routes to OpenAI." };
        foreach (var item in ModelItems(models))
        {
            if ((String(item, "model_id") ?? String(item, "id")) is not { Length: > 0 } model
                || Property(item, "active").ValueKind == JsonValueKind.False) continue;
            var type = ModelType(item);
            // Samtal's model catalog describes other audio capabilities not exposed by the legacy adapter.
            if (type is not ("speech" or "language") || !seen.Add(model)) continue;
            if (type == "speech") speech.Add(model);
            yield return new() { Id = model, Name = String(item, "name") ?? model, Type = type,
                OwnedBy = "Samtal", Description = String(item, "description") };
        }

        JsonElement voices;
        try { voices = await NativeHttp.GetAsync<JsonElement>(client, "voices", Bearer(key), ct); }
        catch (HttpRequestException) when (!ct.IsCancellationRequested) { yield break; }
        foreach (var voice in Array(voices.ValueKind == JsonValueKind.Array ? voices : Property(voices, "voices")))
        {
            var voiceId = String(voice, "voice_id") ?? String(voice, "voiceId") ?? String(voice, "id");
            if (!ValidVoice(voiceId)) continue;
            var labels = Property(voice, "labels");
            var language = String(labels, "language") ?? String(voice, "language");
            var gender = String(labels, "gender") ?? String(voice, "gender");
            var tags = new[] { "voice", language, gender }.OfType<string>().Where(tag => tag.Length > 0).Distinct().ToArray();
            foreach (var model in speech.DefaultIfEmpty(DefaultModel))
            {
                var shortcut = $"{model}/{voiceId}";
                if (!seen.Add(shortcut)) continue;
                yield return new() { Id = shortcut, Name = shortcut, Type = "speech", OwnedBy = "Samtal", Tags = tags,
                    Description = String(voice, "description") ?? $"Samtal voice {String(voice, "name") ?? voiceId}." };
            }
        }
    }

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, false, ct);

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, true, ct);

    public async Task<OpenAIEmbeddingResponse> EmbedAsync(OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => (await EmbedWithMetadataAsync(request, headers, ct)).Result;

    public async Task<(OpenAIEmbeddingResponse Result, JsonElement Body, Dictionary<string, string?> Headers)> EmbedWithMetadataAsync(
        OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, "embeddings",
            NativeOptionsPayload.Build(request, Id, Json), ChatAuth(), headers, Json, ct);
        if (Property(body, "data").ValueKind != JsonValueKind.Array) throw new JsonException("Missing Samtal embeddings.");
        var result = body.Deserialize<OpenAIEmbeddingResponse>(Json) ?? throw new JsonException("Missing Samtal embedding response.");
        result.Model = String(body, "model") ?? request.Model;
        return (result, body, NativeHttp.SafeResponseMetadataHeaders(upstream));
    }

    private static readonly HashSet<string> SpeechOverrides = new(StringComparer.Ordinal) { "speed" };

    private async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, bool stream, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("Samtal speech requires text.");
        var fields = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true, scopedOverrides: SpeechOverrides);
        var model = request.Model.Split('/', 2);
        var modelId = model[0];
        var configuredVoice = Take("voice_id", "voiceId");
        var voice = (model.Length == 2 ? model[1] : request.Voice ?? Text(configuredVoice))?.Trim();
        if (!ValidVoice(voice) || string.IsNullOrWhiteSpace(modelId)) throw new ProviderRequestException("Samtal speech requires a model and a valid voice ID.");
        var configuredFormat = Take("output_format", "outputFormat", "format");
        var format = SpeechWire.Format(request.ResponseFormat ?? Text(configuredFormat));
        if (format == "mp3") format = DefaultFormat;
        var timestamps = Text(Take("include_word_timestamps", "includeWordTimestamps"));
        var path = $"text-to-speech/{Uri.EscapeDataString(voice!)}{(stream ? "/stream" : "")}?output_format={Uri.EscapeDataString(format)}";
        if (timestamps is not null)
        {
            if (!bool.TryParse(timestamps, out var enabled)) throw new ProviderRequestException("include_word_timestamps must be boolean.");
            path += enabled ? "&include_word_timestamps=true" : "&include_word_timestamps=false";
        }

        var language = Take("language_code", "languageCode", "language");
        var settings = Take("voice_settings", "voiceSettings");
        var speed = request.Speed?.ToString(CultureInfo.InvariantCulture) ?? Text(Take("speed"));
        Take("speed", "input", "text", "model", "model_id", "modelId", "voice", "response_format", "stream_format", "instructions");
        if (speed is not null)
        {
            if (!double.TryParse(speed, NumberStyles.Float, CultureInfo.InvariantCulture, out var rate) || rate is < 0.5 or > 2 || !double.IsFinite(rate))
                throw new ProviderRequestException("Samtal speech speed must be between 0.5 and 2.0.");
            fields["speed"] = JsonSerializer.SerializeToElement(rate, Json);
        }
        if (language.ValueKind != JsonValueKind.Undefined) fields["language_code"] = language;
        if (settings.ValueKind != JsonValueKind.Undefined) fields["voice_settings"] = settings;
        fields["text"] = JsonSerializer.SerializeToElement(request.Input, Json);
        fields["model_id"] = JsonSerializer.SerializeToElement(modelId, Json);

        using var client = CreateClient();
        using var outbound = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(fields, options: Json) };
        ChatAuth()(outbound.Headers);
        NativeHttp.ApplyHeaders(outbound, headers);
        using var upstream = await NativeHttp.SendAsync(client, outbound, ct);
        var audio = upstream.Content;
        if (audio.Headers.ContentType?.MediaType is null or "application/octet-stream")
            audio.Headers.ContentType = new(format.Split('_', 2)[0] switch
            {
                "mp3" => "audio/mpeg", "wav" => "audio/wav", "pcm" => "audio/pcm", "opus" => "audio/opus",
                "aac" => "audio/aac", "flac" => "audio/flac", _ => "application/octet-stream"
            });
        var result = new SpeechProviderResponse(audio, NativeMediaOptions.Metadata(Id, new
        {
            model_id = modelId, voice_id = voice, output_format = format,
            headers = NativeHttp.SafeResponseMetadataHeaders(upstream)
        }));
        upstream.Content = null;
        return result;

        JsonElement Take(params string[] aliases)
        {
            JsonElement value = default;
            foreach (var alias in aliases)
                foreach (var name in fields.Keys.Where(name => name.Equals(alias, StringComparison.OrdinalIgnoreCase)).ToArray())
                    if (fields.Remove(name, out var candidate) && value.ValueKind == JsonValueKind.Undefined) value = candidate;
            return value;
        }
    }

    private static string? Text(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
        _ => null
    };

    private static bool ValidVoice(string? value) => value is { Length: > 0 and <= 256 } && value is not ("." or "..")
        && !value.Any(ch => char.IsControl(ch) || ch is '/' or '\\' or '%');
}
