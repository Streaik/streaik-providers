using System.Globalization;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class NarakeetProviderRegistration
{
    public static IServiceCollection AddNarakeet(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, NarakeetProvider.Id, "https://api.narakeet.com/");
        PublicMediaDelivery.AddClient(services, NarakeetProvider.DeliveryClient);
        return services.AddProvider<NarakeetProvider>(NarakeetProvider.Id);
    }
}

internal sealed partial class NarakeetProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IStreamingSpeechProvider, IChatAudioRoutingProvider, IVideoProvider
{
    internal const string Id = "narakeet";
    internal const string DeliveryClient = "narakeet-media-delivery";
    private const string KeyHeader = "x-api-key";
    private const int ShortTextBytes = 1024;
    private const int MaxPolls = 24;
    private static readonly HashSet<string> SpeechFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "text", "voice", "speed", "response_format", "outputFormat", "stream_format", "stream", "instructions", "language" };

    public bool IsSpeechModel(string model) => !string.IsNullOrWhiteSpace(model);
    public bool IsTranscriptionModel(string model) => false;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var voices = await NativeHttp.GetAsync<JsonElement>(client, "voices", headers => headers.Add(KeyHeader, key), ct);
        if (voices.ValueKind != JsonValueKind.Array) throw new JsonException("Expected a Narakeet voice array.");
        var seen = new HashSet<string>(StringComparer.Ordinal) { VideoModel };
        yield return new() { Id = VideoModel, Name = "Narakeet Markdown to Video", OwnedBy = "Narakeet", Type = "video" };
        foreach (var voice in voices.EnumerateArray())
        {
            if (String(voice, "name") is not { } name || string.IsNullOrWhiteSpace(name))
                throw new JsonException("Expected a Narakeet voice name.");
            if (seen.Add(name)) yield return new() { Id = name, Name = name, OwnedBy = "Narakeet", Type = "speech" };
        }
    }

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakCoreAsync(request, streaming: false, ct);

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakCoreAsync(request, streaming: true, ct);

    private async Task<HttpResponseMessage> SpeakCoreAsync(AudioSpeechRequest request, bool streaming, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Input) || string.IsNullOrWhiteSpace(request.Model))
            throw new ProviderRequestException("Narakeet requires a model and text.");
        if (request.Instructions is not null || request.AdditionalProperties?.ContainsKey("language") == true)
            throw new ProviderRequestException("Narakeet selects language by voice; instructions and language are unsupported.", 422);
        var voice = request.Voice ?? request.Model;
        if (string.IsNullOrWhiteSpace(voice)) throw new ProviderRequestException("A Narakeet voice name is required.");
        var format = request.ResponseFormat ?? "mp3";
        var mime = format switch
        {
            "mp3" => "audio/mpeg", "m4a" => "audio/mp4", "wav" => "audio/wav",
            _ => throw new ProviderRequestException("Narakeet speech supports mp3, m4a, and wav.", 422)
        };
        var poll = format == "wav" || Encoding.UTF8.GetByteCount(request.Input) > ShortTextBytes;
        if (poll && streaming)
            throw new ProviderRequestException("Narakeet streaming requires up to 1 KB of text and mp3 or m4a output.", 422);

        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechFields))
        {
            parameters[name] = value.ValueKind switch
            {
                JsonValueKind.String => value.GetString()!,
                JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
                _ => throw new ProviderRequestException("Narakeet query options must be scalar values.")
            };
        }
        parameters["voice"] = voice;
        if (request.Speed is { } speed)
        {
            parameters.Remove("voice-speed");
            parameters["voice-speed"] = speed.ToString(CultureInfo.InvariantCulture);
        }
        var query = string.Join('&', parameters.Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}"));

        using var client = clients.CreateClient(Id);
        using var message = new HttpRequestMessage(HttpMethod.Post, $"text-to-speech/{format}?{query}")
            { Content = new StringContent(request.Input, Encoding.UTF8, "text/plain") };
        message.Headers.Add(KeyHeader, RequiredKey(credentials, Id));
        if (!poll) message.Headers.Accept.ParseAdd("application/octet-stream");
        using var response = await NativeHttp.SendAsync(client, message, ct);
        if (!poll) return Audio(response, mime);

        var submission = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var statusUrl = PublicMediaDelivery.RequirePublicHttpsUri(String(submission, "statusUrl"));
        using var delivery = clients.CreateClient(DeliveryClient);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            for (var attempt = 0; attempt < MaxPolls; attempt++)
            {
                var status = await NativeHttp.GetAsync<JsonElement>(delivery, statusUrl.AbsoluteUri, static _ => { }, timeout.Token);
                var finished = Property(status, "finished").ValueKind;
                if (finished is not (JsonValueKind.True or JsonValueKind.False))
                    throw new JsonException("Narakeet speech status is missing its finished flag.");
                if (finished == JsonValueKind.True)
                {
                    if (Property(status, "succeeded").ValueKind != JsonValueKind.True)
                        throw new IOException("Narakeet speech generation failed.");
                    using var asset = new HttpRequestMessage(HttpMethod.Get, PublicMediaDelivery.RequirePublicHttpsUri(String(status, "result")));
                    using var audio = await NativeHttp.SendAsync(delivery, asset, timeout.Token);
                    // Signed continuation URLs are transport details, not response metadata.
                    var native = ToObject(status);
                    native.Remove("result");
                    return Audio(audio, mime, native);
                }
                if (attempt + 1 < MaxPolls) await Task.Delay(TimeSpan.FromSeconds(5), timeout.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            throw new IOException("Timed out waiting for Narakeet speech.");
        }
        throw new IOException("Timed out waiting for Narakeet speech.");
    }

    private static HttpResponseMessage Audio(HttpResponseMessage response, string mime, System.Text.Json.Nodes.JsonObject? status = null)
    {
        var content = response.Content;
        if (content.Headers.ContentLength == 0) throw new IOException("Narakeet returned no speech audio.");
        if (content.Headers.ContentType?.MediaType is { } type && type != "application/octet-stream"
            && !type.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)) throw new IOException("Unexpected Narakeet audio content type.");
        var safeHeaders = NativeHttp.SafeResponseMetadataHeaders(response);
        var metadata = NativeMediaOptions.Metadata(Id, new { bytes = content.Headers.ContentLength, headers = safeHeaders, status });
        content.Headers.ContentType = new MediaTypeHeaderValue(mime);
        // Transfer ownership of the upstream body to the gateway (no buffering for binary/SSE output).
        response.Content = null;
        return new SpeechProviderResponse(content, metadata);
    }
}
