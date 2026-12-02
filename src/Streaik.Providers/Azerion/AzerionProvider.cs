using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class AzerionRegistration
{
    public static IServiceCollection AddAzerion(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, AzerionProvider.Id, "https://api.azerion.ai/v1/");
        PublicMediaDelivery.AddClient(services, AzerionProvider.Delivery);
        return services.AddProvider<AzerionProvider>(AzerionProvider.Id);
    }
}

internal sealed partial class AzerionProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IImageModelRoutingProvider,
        IStreamingImagesProvider, IStreamingSpeechProvider, IChatAudioRoutingProvider, IVideoProvider
{
    internal const string Id = "azerion";
    internal const string Delivery = "azerion-delivery";
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "voice", "response_format", "speed", "instructions", "language", "stream", "stream_format" };

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (IsVeo(model.Id)) continue; // Veo uses a different endpoint from the task/status API.
            model.Type = IsVideoModel(model.Id) ? "video" : IsImageModel(model.Id) ? "image" : IsSpeechModel(model.Id) ? "speech"
                : model.Type == "model" ? "language" : model.Type;
            yield return model;
        }
    }

    internal static bool IsVeo(string model) => model.Contains("veo", StringComparison.OrdinalIgnoreCase);
    internal static bool IsVideoModel(string model) => !IsVeo(model) && HasPart(model, "seedance", "video", "kling", "wan", "wan2", "sora", "i2v", "t2v");
    private static bool IsImageModel(string model) => !IsVideoModel(model) && HasPart(model, "image", "seedream", "flux", "imagen", "dalle", "recraft", "sdxl");
    public Task<bool> IsImageModelAsync(string model, CancellationToken ct) => Task.FromResult(IsImageModel(model));
    public bool IsSpeechModel(string model) => HasPart(model, "tts", "kokoro", "speech", "orpheus", "cartesia");
    public bool IsTranscriptionModel(string model) => false;

    private static bool HasPart(string model, params string[] parts)
        => model[(model.LastIndexOf('/') + 1)..].Split('-', '_', '.').Intersect(parts, StringComparer.OrdinalIgnoreCase).Any();

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Voice)) throw new ProviderRequestException("Azerion speech requires a voice.");
        var format = request.ResponseFormat?.Trim().ToLowerInvariant() ?? "mp3";
        var payload = NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechControls);
        NativeMediaOptions.Set(payload, "model", request.Model);
        NativeMediaOptions.Set(payload, "input", request.Input);
        NativeMediaOptions.Set(payload, "voice", request.Voice.Trim());
        NativeMediaOptions.Set(payload, "response_format", format);
        if (request.Speed is { } speed) NativeMediaOptions.Set(payload, "speed", speed);
        using var client = CreateClient();
        using var message = new HttpRequestMessage(HttpMethod.Post, "audio/speech")
        { Content = JsonContent.Create(payload, options: Json) };
        ChatAuth()(message.Headers);
        NativeHttp.ApplyHeaders(message, headers);
        message.Headers.Accept.ParseAdd("audio/*");
        var response = await NativeHttp.SendAsync(client, message, ct);
        if (response.Content.Headers.ContentType?.MediaType is null or "application/octet-stream" && format switch
        {
            "mp3" => "audio/mpeg", "opus" => "audio/opus", "aac" => "audio/aac", "flac" => "audio/flac", "wav" => "audio/wav", _ => null
        } is { } mime) response.Content.Headers.ContentType = new(mime);
        return response;
    }

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct); // The gateway frames the binary audio as client SSE events.
}
