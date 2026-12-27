using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class SpeechallRegistration
{
    public static IServiceCollection AddSpeechall(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SpeechallProvider.Id, "https://api.speechall.com/v1/");
        return services.AddProvider<SpeechallProvider>(SpeechallProvider.Id);
    }
}

internal sealed class SpeechallProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IRealtimeTokenProvider, ITranscriptionProvider, INativeAudioTranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "speechall";
    private readonly CompatibleTranscriptionEndpoints transcriptions = new(clients, credentials, Id,
        path: "openai-compatible/audio/transcriptions", includeResponseMetadata: true, acceptPlainText: true,
        acceptSubtitles: true, parseSubRip: true, sanitizeResponseMetadata: true, legacyMetadata: true);

    public bool IsSpeechModel(string model) => false;
    public bool IsTranscriptionModel(string model) => model.Contains('.') && model.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { Length: > 0 } key) yield break;
        using var client = clients.CreateClient(Id);
        foreach (var row in Array(await ModelsAsync(client, key, ct)))
        {
            if (String(row, "id") is not { } id || !IsTranscriptionModel(id) || !Available(row)) continue;
            yield return new() { Id = id, Name = String(row, "display_name") ?? id, Description = String(row, "description"),
                OwnedBy = Id, Type = "transcription", Tags = Streamable(row) ? ["realtime"] : null };
        }
    }

    public async Task<RealtimeTokenResponse> CreateRealtimeTokenAsync(string model, RealtimeTokenRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        RealtimeOptions.ValidateNativeConfig(request.SessionConfig);
        var options = RealtimeOptions.Read(request, Id);
        if (!IsTranscriptionModel(model) || options.Any(field => field.Key != "language"))
            throw new ProviderRequestException("Speechall realtime requires a model and supports only the language option.");
        var language = "en";
        if (options.TryGetPropertyValue("language", out var node) && node is not null)
        {
            if (node is not System.Text.Json.Nodes.JsonValue value || !value.TryGetValue<string>(out var requested)
                || requested.Length is < 2 or > 35 || !requested.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                throw new ProviderRequestException("Invalid Speechall transcription language.");
            language = requested;
        }
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        if (!Array(await ModelsAsync(client, key, ct)).Any(row => String(row, "id") == model && Available(row) && Streamable(row)))
            throw new ProviderRequestException("Select an available Speechall streaming model.", 422);

        var expires = DateTimeOffset.UtcNow.AddSeconds(60).ToUnixTimeSeconds();
        using var outgoing = new HttpRequestMessage(HttpMethod.Post, "streaming-token");
        outgoing.Headers.Authorization = new("Bearer", key);
        using var upstream = await client.SendAsync(outgoing, HttpCompletionOption.ResponseHeadersRead, ct);
        // Never propagate the credential response body as a provider error.
        if (!upstream.IsSuccessStatusCode)
            throw new ProviderRequestException("Speechall could not issue a streaming token.", (int)upstream.StatusCode);
        var body = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        var token = RealtimeOptions.Required(body, "token", key);
        if (token.Length > 4096 || token.Contains(key, StringComparison.Ordinal)
            || !token.All(c => char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c)))
            throw new JsonException("Invalid Speechall streaming credential.");
        return new() { Token = token, ExpiresAt = expires, Url = "wss://api.speechall.com/v1/transcribe?model="
            + Uri.EscapeDataString(model) + "&language=" + Uri.EscapeDataString(language) + "&output_format=json" };
    }

    private static Task<JsonElement> ModelsAsync(HttpClient client, string key, CancellationToken ct)
        => NativeHttp.GetAsync<JsonElement>(client, "speech-to-text-models", NativeHttp.Bearer(key), ct);

    private static bool Available(JsonElement row) => Property(row, "is_available").ValueKind != JsonValueKind.False;
    private static bool Streamable(JsonElement row) => Property(row, "streamable").ValueKind == JsonValueKind.True;

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => transcriptions.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request["stream"] == "true") throw new ProviderRequestException("Use a Speechall realtime session for streaming microphone audio.", 422);
        return transcriptions.NativeAsync(model, request, headers, ct, bracketArrays: true);
    }
}
