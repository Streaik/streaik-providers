using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.ReGraph;

public static class ReGraphProviderRegistration
{
    public static IServiceCollection AddReGraph(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ReGraphProvider.Id, "https://api.regraph.tech/v1/");
        PublicMediaDelivery.AddClient(services, ReGraphProvider.Assets);
        return services.AddProvider<ReGraphProvider>(ReGraphProvider.Id);
    }
}

internal sealed class ReGraphProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IImageProvider, IStreamingImagesProvider,
        IStreamingSpeechProvider, ITranscriptionProvider, INativeAudioTranscriptionProvider, IStreamingTranscriptionProvider
{
    internal const string Id = "regraph";
    internal const string Assets = "regraph-assets";
    private static readonly HashSet<string> ImageControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "stream", "n", "size", "response_format", "partial_images" };
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "voice", "response_format", "stream", "stream_format" };
    // ReGraph's public /models catalog lists text models. Retain AI Happy's separate media model listings.
    private static readonly (string Id, string Type)[] MediaModels =
    [
        ("dall-e-3", "image"), ("sdxl", "image"), ("tts-1", "speech"),
        ("whisper-1", "transcription"), ("whisper-v3-turbo", "transcription"),
        ("gpt-4o-transcribe", "transcription"), ("gpt-4o-mini-transcribe", "transcription")
    ];
    private readonly CompatibleTranscriptionEndpoints transcriptions = new(clients, credentials, Id, "audio/transcriptions",
        includeResponseMetadata: true, batchResponseFormat: "json", sanitizeResponseMetadata: true, acceptPlainText: true);

    protected override bool AcceptChatOptionEnvelopes => true;
    protected override bool HasPublicCatalog => true;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        var raw = await NativeHttp.GetAsync<JsonElement>(client, "models", _ => { }, ct);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in Array(Property(raw, "models")))
        {
            if (String(row, "id") is not { Length: > 0 } id || !seen.Add(id) || Property(row, "active").ValueKind == JsonValueKind.False) continue;
            var input = Price(row, "price_per_1k_tokens");
            var output = Price(row, "price_per_1k_output_tokens") ?? input;
            var category = (String(row, "type") ?? String(row, "category"))?.ToLowerInvariant();
            var type = category switch
            {
                "image" or "image_generation" or "text-to-image" or "text_to_image" => "image",
                "speech" or "tts" or "text-to-speech" or "text_to_speech" => "speech",
                "transcription" or "stt" or "speech-to-text" or "speech_to_text" => "transcription",
                _ when id.Contains("whisper", StringComparison.OrdinalIgnoreCase) => "transcription",
                _ => MediaModels.FirstOrDefault(model => model.Id.Equals(id, StringComparison.OrdinalIgnoreCase)).Type ?? "language"
            };
            yield return new() { Id = id, Name = String(row, "name") ?? id, Type = type, OwnedBy = String(row, "provider") ?? "ReGraph",
                ContextWindow = Property(row, "context_length") is { ValueKind: JsonValueKind.Number } length && length.TryGetInt32(out var count) ? count : null,
                Pricing = input is > 0 && output is > 0 ? new() { Input = input.Value, Output = output.Value } : null };
        }
        foreach (var (id, type) in MediaModels)
            if (seen.Add(id)) yield return new() { Id = id, Name = id, Type = type, OwnedBy = "ReGraph" };
    }

    private static decimal? Price(JsonElement row, string name) => Property(row, name) is { ValueKind: JsonValueKind.Number } value
        && value.TryGetDecimal(out var price) ? price / 1000m : null;

    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => GenerateAsync(request, request.ResponseFormat == "url", headers, ct);

    private async Task<OpenAIImagesResponse> GenerateAsync(OpenAIImageGenerationRequest request, bool returnUrl, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var properties = JsonSerializer.SerializeToElement(request, Json).EnumerateObject()
            .ToDictionary(property => property.Name, property => property.Value, StringComparer.Ordinal);
        var fields = Read(Id, properties, ImageControls);
        Set(fields, "model", request.Model);
        Set(fields, "prompt", request.Prompt);
        if (request.N is { } count) Set(fields, "n", count);
        if (request.Size is { } size) Set(fields, "size", size);
        Set(fields, "response_format", returnUrl ? "url" : "b64_json");
        var key = ApiKey();
        using var client = CreateClient();
        var raw = await NativeHttp.PostAsync<Dictionary<string, JsonElement>, JsonElement>(client, "images/generations", fields, NativeHttp.Bearer(key), headers, Json, ct);
        var result = CompatibleImageGeneration.ReadResult(SafeResult(raw, key), Id, request.OutputFormat ?? "png", wrapProviderMetadata: true);
        if (!returnUrl)
        {
            using var assets = CreateClient(Assets);
            await CompatibleImageGeneration.InlineImagesAsync(assets, result, ct);
        }
        return result;
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("ReGraph does not support image editing.", 422);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateAsync(request, false, headers, ct), false, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("ReGraph does not support image editing.", 422);

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var format = SpeechWire.Format(request.ResponseFormat);
        var fields = Read(Id, request.AdditionalProperties, SpeechControls);
        Set(fields, "model", request.Model);
        Set(fields, "input", request.Input);
        Set(fields, "voice", request.Voice);
        Set(fields, "response_format", format);
        var key = ApiKey();
        using var client = CreateClient();
        var (raw, _) = await NativeHttp.PostJsonAsync(client, "audio/speech", fields, NativeHttp.Bearer(key), headers, Json, ct);
        var data = Property(raw, "data");
        var audio = String(raw, "audio") ?? String(data, "audio");
        if (string.IsNullOrWhiteSpace(audio)) throw new JsonException("ReGraph returned no audio.");
        if (audio.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && audio.IndexOf(',') is >= 0 and var separator)
            audio = audio[(separator + 1)..];
        byte[] bytes;
        try { bytes = Convert.FromBase64String(audio); }
        catch (FormatException ex) { throw new JsonException("ReGraph returned invalid audio.", ex); }
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue(format switch
        {
            "mp3" => "audio/mpeg", "opus" => "audio/opus", "aac" => "audio/aac", "flac" => "audio/flac", "wav" => "audio/wav",
            "pcm" => "audio/pcm", _ => "application/octet-stream"
        });
        // The audio is delivered in the contract's audio field, not duplicated in provider metadata.
        var metadata = System.Text.Json.Nodes.JsonNode.Parse(raw.GetRawText())!.AsObject();
        metadata.Remove("audio");
        if (metadata["data"] is System.Text.Json.Nodes.JsonObject item) item.Remove("audio");
        return new SpeechProviderResponse(content, Metadata(Id, SafeResult(JsonSerializer.SerializeToElement(metadata, Json), key)));
    }

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => transcriptions.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => transcriptions.NativeAsync(model, request, headers, ct, emulateStreaming: true, bracketArrays: true);

    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct) => transcriptions.StreamAsync(request, headers, ct, emulateStreaming: true);
}
