using System.Globalization;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class HetafRegistration
{
    public static IServiceCollection AddHetaf(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, HetafProvider.Id, "https://api.hetaf.ai/api/v1/");
        return services.AddProvider<HetafProvider>(HetafProvider.Id);
    }
}

internal sealed class HetafProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IChatAudioRoutingProvider,
      ISpeechProvider, ITranscriptionProvider, IRawAudioTranscriptionProvider
{
    internal const string Id = "hetaf";
    private const string Speech = "hetaf-tts";
    private const string Charge = "X-Hetaf-Credits-Charged";
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase) { "model", "text", "input" };

    protected override bool AcceptChatOptionEnvelopes => true;
    protected override string ChatEndpointFor(string model) => model is "hetaf-chat" or "hetaf-chat-pro"
        ? base.ChatEndpointFor(model) : throw new ProviderRequestException("Unsupported Hetaf chat model.");

    public bool IsSpeechModel(string model) => model == Speech || model.StartsWith(Speech + "/", StringComparison.Ordinal);
    public bool IsTranscriptionModel(string model) => model is "hetaf-stt" or "hetaf-stt-saudi";

    protected override IEnumerable<string?> ReadModelTypes(JsonElement model) => String(model, "id") switch
    {
        "hetaf-chat" or "hetaf-chat-pro" => ["language"],
        Speech => ["speech"],
        "hetaf-stt" or "hetaf-stt-saudi" => ["transcription"],
        _ => []
    };

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        await foreach (var model in base.ListModelsAsync(ct)) yield return model;
        using var client = CreateClient();
        var voices = await NativeHttp.GetAsync<JsonElement>(client, "voices", ChatAuth(), ct);
        foreach (var voice in Array(Property(voices, "data")))
        {
            if (String(voice, "id") is not { Length: > 0 } id) continue;
            yield return new Model { Id = $"{Speech}/{id}", Type = "speech", Name = String(voice, "name") ?? id,
                OwnedBy = Id, Tags = ["voice"], Description = String(voice, "accent") };
        }
    }

    private static string Language(string? language, string model)
    {
        language = string.IsNullOrWhiteSpace(language) ? "ar" : language;
        if (language is not ("ar" or "en") || model == "hetaf-stt-saudi" && language != "ar")
            throw new ProviderRequestException("Hetaf supports ar and en; Saudi transcription supports only ar.");
        return language;
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, Reserved);
        if (!IsSpeechModel(request.Model) || string.IsNullOrEmpty(request.Input) || request.Input.EnumerateRunes().Count() > 5000
            || request.StreamFormat == "sse" || request.ResponseFormat is not (null or "wav")
            || NativeMediaOptions.StringOption(options, "format") is not (null or "wav"))
            throw new ProviderRequestException("Hetaf speech requires 1–5000 characters and returns binary WAV only.");
        var voice = request.Model.Split('/', 2).ElementAtOrDefault(1) ?? request.Voice ?? NativeMediaOptions.StringOption(options, "voice");
        var language = Language(NativeMediaOptions.StringOption(options, "language"), Speech);
        var payload = new { text = request.Input, language, model = Speech, format = "wav", voice };
        using var client = CreateClient();
        using var upstream = await SendAsync(client, HttpMethod.Post, "tts", JsonContent.Create(payload, options: Json), "Bearer", ApiKey(), headers, ct);
        if (upstream.Content.Headers.ContentType?.MediaType != "audio/wav" || upstream.Content.Headers.ContentLength == 0)
            throw new JsonException("Hetaf did not return WAV audio.");

        // Native credits are SAR, never a gateway USD cost. Keep the original header as well as the decimal value.
        var captured = NativeHttp.SafeResponseMetadataHeaders(upstream);
        decimal? credits = null;
        if (upstream.Headers.TryGetValues(Charge, out var values) && values.FirstOrDefault() is { } raw
            && decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var amount) && amount >= 0)
        {
            captured[Charge] = raw;
            credits = amount;
        }
        var metadata = NativeMediaOptions.Metadata(Id, new { headers = captured, credits_charged = credits, audioFormat = "wav", sampleRate = 16000 });
        var result = SpeechProviderResponse.TakeAudio(upstream, payload, metadata);
        if (credits.HasValue) result.ResponseHeaders![Charge] = captured[Charge];
        return result;
    }

    private async Task<HttpResponseMessage> SendAudioAsync(string model, Stream audio, string mediaType, string? language,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Unsupported Hetaf transcription model.");
        if (!MediaTypeHeaderValue.TryParse(mediaType, out var type) || type.MediaType?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) != true)
            throw new ProviderRequestException("Hetaf requires an audio Content-Type.", 415);
        var path = $"stt?language={Language(language, model)}&model={model}";
        using var client = CreateClient();
        using var content = new StreamContent(audio);
        content.Headers.ContentType = type;
        return await SendAsync(client, HttpMethod.Post, path, content, "Bearer", ApiKey(), headers, ct);
    }

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Files.Count != 1 || request.Files.GetFile("file") is not { Length: > 0 } file || request["stream"] == "true"
            || request["response_format"].ToString() is not ("" or "json" or "verbose_json"))
            throw new ProviderRequestException("Hetaf requires one audio file and returns non-streaming JSON.");
        await using var audio = file.OpenReadStream();
        return await SendAudioAsync(model, audio, file.ContentType, request["language"].FirstOrDefault(), headers, ct);
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = NativeMediaOptions.Read(Id, options, Reserved);
        language ??= NativeMediaOptions.StringOption(fields, "language");
        using var response = await SendAudioAsync(model, audio, mediaType, language, headers, ct);
        var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        return new() { Text = String(body, "transcript") ?? throw new JsonException("Missing Hetaf transcript."),
            Language = String(body, "language"), DurationInSeconds = Property(body, "duration_seconds") is { ValueKind: JsonValueKind.Number } duration
                ? duration.GetDouble() : null, Usage = UsageCounts(body, "duration_seconds", "credits_charged"),
            ProviderMetadata = NativeMediaOptions.Metadata(Id, body),
            Response = new() { Timestamp = DateTime.UtcNow, ModelId = model, Body = body, Headers = NativeHttp.SafeResponseMetadataHeaders(response) } };
    }
}
