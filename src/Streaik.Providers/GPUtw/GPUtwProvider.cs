using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class GPUtwRegistration
{
    public static IServiceCollection AddGPUtw(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, GPUtwProvider.Id, "https://models.gputw.ai/v1/");
        return services.AddProvider<GPUtwProvider>(GPUtwProvider.Id);
    }
}

internal sealed class GPUtwProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id, errorCode: Code), INativeChatOptionsProvider, IChatAudioRoutingProvider,
        ITranscriptionProvider, IRawAudioTranscriptionProvider, INativeAudioSpeechProvider, IStreamingSpeechProvider
{
    internal const string Id = "gputw";
    private const string Voice = "tw-female-1";
    private const int MaxAudioBytes = 25 * 1024 * 1024;
    private readonly CompatibleTranscriptionEndpoints transcription = new(clients, credentials, Id, "audio/transcriptions",
        includeResponseMetadata: true, acceptPlainText: true, acceptSubtitles: true, sanitizeResponseMetadata: true,
        legacyMetadata: true, extendedAudioFormats: true, errorCode: Code);

    private static string? Code(JsonElement body) => String(Property(body, "error"), "code");
    public bool UsesScopedChatOptions => true;
    public bool IsSpeechModel(string model) => model == "breezyvoice";
    public bool IsTranscriptionModel(string model) => model == "breeze-asr-25";

    public override IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct)
        => StaticModelListing.IntersectAsync(Id, base.ListModelsAsync(ct), ct);

    protected override object BuildCompatiblePayload(ChatCompletionOptions request, bool stream)
    {
        var body = NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);
        var count = 0;
        foreach (var message in Array(body.GetValueOrDefault("messages")))
        foreach (var part in Array(Property(message, "content")))
        {
            if (String(part, "type") != "image_url") continue;
            var url = String(Property(part, "image_url"), "url");
            if (++count > 4 || url is null || !(url.StartsWith("data:image/png;base64,", StringComparison.OrdinalIgnoreCase)
                || url.StartsWith("data:image/jpeg;base64,", StringComparison.OrdinalIgnoreCase)
                || url.StartsWith("data:image/webp;base64,", StringComparison.OrdinalIgnoreCase)))
                throw new ProviderRequestException("GPUtw accepts at most four inline PNG, JPEG or WebP images.");
        }
        return body;
    }

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (bool.TryParse(request["stream"], out var stream) && stream)
            throw new ProviderRequestException("GPUtw transcription is batch-only.", 422);
        if (request.Files.Count != 1 || request.Files.GetFile("file") is not { Length: > 0 } file)
            throw new ProviderRequestException("Expected one nonempty audio file.");
        if (file.Length > MaxAudioBytes) throw new ProviderRequestException("GPUtw accepts audio up to 25 MB.", 413);
        return transcription.NativeAsync(model, request, headers, ct);
    }

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (audio.CanSeek && audio.Length - audio.Position > MaxAudioBytes)
            throw new ProviderRequestException("GPUtw accepts audio up to 25 MB.", 413);
        return transcription.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);
    }

    public Task<HttpResponseMessage> SpeakNativeAsync(string model, JsonElement request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SendSpeechAsync(model, request.EnumerateObject().ToDictionary(p => p.Name, p => p.Value), headers, ct);

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SendSpeechAsync(request.Model, NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true), headers, ct);

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct); // Stream the binary response; only the Gateway supplies SSE framing.

    private async Task<HttpResponseMessage> SendSpeechAsync(string model, Dictionary<string, JsonElement> body,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = ApiKey();
        var limit = key.StartsWith("gtv_test_", StringComparison.Ordinal) ? 200 : 2000;
        if (body.GetValueOrDefault("input") is not { ValueKind: JsonValueKind.String } input || input.GetString() is not { Length: > 0 } text
            || text.EnumerateRunes().Count() > limit)
            throw new ProviderRequestException($"GPUtw speech requires 1–{limit} input characters.");
        if (body.TryGetValue("voice", out var voice) && (voice.ValueKind != JsonValueKind.String || !voice.ValueEquals(Voice)))
            throw new ProviderRequestException("GPUtw supports only the tw-female-1 preset voice.");
        if (body.TryGetValue("response_format", out var format) && (format.ValueKind != JsonValueKind.String || format.GetString() is not ("mp3" or "wav" or "opus" or "pcm")))
            throw new ProviderRequestException("GPUtw speech supports mp3, wav, opus and pcm.");
        if (body.TryGetValue("speed", out var speed) && (speed.ValueKind != JsonValueKind.Number || speed.GetDouble() is < 0.25 or > 4))
            throw new ProviderRequestException("GPUtw speech speed must be between 0.25 and 4.");
        NativeMediaOptions.Set(body, "model", model);
        NativeMediaOptions.Set(body, "voice", Voice);
        body.Remove("stream_format");
        using var client = CreateClient();
        using var upstream = await SendAsync(client, HttpMethod.Post, "audio/speech", JsonContent.Create(body, options: Json), "Bearer", key, headers, ct, Code);
        var usage = new { input_characters = Math.Max(1, text.Trim().EnumerateRunes().Count()) };
        return SpeechProviderResponse.TakeAudio(upstream, body, new() { [Id] = JsonSerializer.SerializeToElement(new { usage }) });
    }
}
