using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class TokenLabRegistration
{
    public static IServiceCollection AddTokenLab(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, TokenLabProvider.Id, "https://api.tokenlab.sh/");
        PublicMediaDelivery.AddClient(services, TokenLabProvider.Assets);
        return services.AddProvider<TokenLabProvider>(TokenLabProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class TokenLabProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleTextProvider(clients, credentials, Id, "messages", "v1/", nativeOptionEnvelopes: true), IImageProvider,
        IStreamingImagesProvider, IStreamingSpeechProvider, ITranscriptionProvider, INativeAudioTranscriptionProvider, IVideoProvider
{
    internal const string Id = "tokenlab", Assets = "tokenlab-assets";
    private readonly CompatibleTranscriptionEndpoints transcription = new(clients, credentials, Id,
        includeResponseMetadata: true, batchResponseFormat: null, sanitizeResponseMetadata: true, legacyMetadata: true,
        bracketBatchArrays: false, transcriptText: body => String(body, "transcription"));

    protected override bool AcceptChatOptionEnvelopes => true;

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        fields.Remove("stream_format");
        fields.Remove("stream");
        return SpeechWire.SendAsync(CreateClient(), Id, fields, ChatAuth(), headers, SpeechWire.Format(request.ResponseFormat),
            false, ct, path: "v1/audio/speech");
    }

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => transcription.NativeAsync(model, request, headers, ct, emulateStreaming: true, bracketArrays: true);

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => transcription.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { Length: > 0 } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = CreateClient();
        var root = await NativeHttp.GetAsync<JsonElement>(client, "v1beta/models", Bearer(key), ct);
        var seen = new HashSet<(string, string)>();
        foreach (var item in Array(Property(root, "data")))
        {
            if (String(item, "name") is not { Length: > 0 } id || Property(item, "active").ValueKind == JsonValueKind.False) continue;
            var types = Array(Property(item, "types")).Append(Property(item, "type"))
                .Where(type => type.ValueKind == JsonValueKind.String).Select(type => type.GetString())
                .Where(type => type is "language" or "image" or "speech" or "transcription" or "video").Select(type => type!);
            foreach (var type in types.DefaultIfEmpty("language"))
                if (seen.Add((id, type)))
                    yield return new() { Id = id, Type = type, Name = String(item, "display_name") ?? id,
                        OwnedBy = String(item, "owned_by") ?? "TokenLab", Description = String(item, "description"),
                        ContextWindow = ReadContextWindow(item), MaxTokens = ReadMaxTokens(item) };
        }
    }
}
