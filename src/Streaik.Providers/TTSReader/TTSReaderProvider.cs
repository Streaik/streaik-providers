using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class TTSReaderProviderRegistration
{
    public static IServiceCollection AddTTSReader(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, TTSReaderProvider.Id, "https://ttsreader.com/api/");
        return services.AddProvider<TTSReaderProvider>(TTSReaderProvider.Id);
    }
}

internal sealed class TTSReaderProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : ISpeechProvider, IChatAudioRoutingProvider, IModelListingProvider
{
    internal const string Id = "ttsreader";
    private const string ModelId = "ttsSync";
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
        { "model", "text", "input", "instructions", "response_format", "stream_format", "stream", "speed" };

    public bool IsSpeechModel(string model) => model.Equals(ModelId, StringComparison.OrdinalIgnoreCase);
    public bool IsTranscriptionModel(string model) => false;
    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct)
        => StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct);

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("TTSReader supports only the ttsSync model.", 422);
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("TTSReader requires text input.");
        var payload = NativeMediaOptions.Read(Id, request.AdditionalProperties, Reserved);
        var voice = (request.Voice ?? ReadString("voice"))?.Trim();
        var language = ReadString("language")?.Trim();
        if (string.IsNullOrWhiteSpace(voice) || string.IsNullOrWhiteSpace(language))
            throw new ProviderRequestException("TTSReader requires a voice and language.");
        var rate = request.Speed ?? ReadRate();
        var quality = ReadString("quality");
        NativeMediaOptions.Set(payload, "text", request.Input);
        NativeMediaOptions.Set(payload, "voice", voice);
        NativeMediaOptions.Set(payload, "language", language);
        if (rate is { } speed) NativeMediaOptions.Set(payload, "rate", speed);
        if (!string.IsNullOrWhiteSpace(quality)) NativeMediaOptions.Set(payload, "quality", quality);

        using var client = clients.CreateClient(Id);
        var key = RequiredKey(credentials, Id);
        using var message = new HttpRequestMessage(HttpMethod.Post, ModelId) { Content = JsonContent.Create(payload, options: Json) };
        message.Headers.Authorization = new("Bearer", $"UAPI-{key}");
        message.Headers.Accept.ParseAdd("audio/mpeg");
        NativeHttp.ApplyHeaders(message, headers);
        using var response = await NativeHttp.SendAsync(client, message, ct);
        var content = response.Content;
        if (content.Headers.ContentLength == 0 || content.Headers.ContentType?.MediaType?.ToLowerInvariant()
            is not (null or "audio/mpeg" or "audio/mp3" or "application/octet-stream"))
            throw new JsonException("Expected a nonempty TTSReader MP3 response.");
        var safe = NativeHttp.SafeResponseMetadataHeaders(response).ToDictionary(header => header.Key,
            header => ProviderErrorText.Sanitize(header.Value, [key, $"UAPI-{key}"]), StringComparer.OrdinalIgnoreCase);
        content.Headers.ContentType = new("audio/mpeg");
        var result = new SpeechProviderResponse(content, NativeMediaOptions.Metadata(Id, new { headers = safe }));
        response.Content = null; // Transfer the audio stream to the gateway.
        return result;

        JsonElement Take(string name)
        {
            JsonElement value = default;
            foreach (var alias in payload.Keys.Where(x => x.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray())
                if (payload.Remove(alias, out var item)) value = item;
            return value;
        }

        string? ReadString(string name) => Take(name) switch
        {
            { ValueKind: JsonValueKind.String } value => value.GetString(),
            { ValueKind: JsonValueKind.Undefined or JsonValueKind.Null } => null,
            _ => throw new ProviderRequestException($"TTSReader {name} must be a string.")
        };

        double? ReadRate() => Take("rate") switch
        {
            { ValueKind: JsonValueKind.Number } value when value.TryGetDouble(out var number) && double.IsFinite(number) => number,
            { ValueKind: JsonValueKind.Undefined or JsonValueKind.Null } => null,
            _ => throw new ProviderRequestException("TTSReader rate must be a number.")
        };
    }
}
