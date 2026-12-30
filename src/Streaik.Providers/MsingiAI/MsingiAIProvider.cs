using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class MsingiAIRegistration
{
    public static IServiceCollection AddMsingiAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, MsingiAIProvider.Id, "https://api.msingiai.com/v1/");
        return services.AddProvider<MsingiAIProvider>(MsingiAIProvider.Id);
    }
}

internal sealed class MsingiAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IStreamingSpeechProvider, ITranscriptionProvider, IStreamingTranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "msingiai";
    // Scoped to the request: the model and custom voice lists are workspace-specific.
    private Model[]? models;

    private async Task<Model[]> ModelsAsync(CancellationToken ct)
    {
        if (models is not null) return models;
        using var client = clients.CreateClient(Id);
        var catalog = await NativeHttp.GetAsync<JsonElement>(client, "models", NativeHttp.Bearer(RequiredKey(credentials, Id)), ct);
        var cards = new List<Model>();
        foreach (var item in Array(catalog))
        {
            var name = String(item, "logical_name");
            var type = String(item, "capability") switch { "tts" => "speech", "asr" => "transcription", _ => null };
            if (string.IsNullOrWhiteSpace(name) || type is null) continue;
            cards.Add(new() { Id = name, Name = name, Type = type, Description = String(item, "description"), OwnedBy = Id });
        }
        return models = cards.DistinctBy(card => (card.Id, card.Type)).ToArray();
    }

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id))) yield break;
        var catalog = await ModelsAsync(ct);
        foreach (var model in catalog) yield return model;
        if (!catalog.Any(m => m.Type == "speech")) yield break;
        using var client = clients.CreateClient(Id);
        JsonElement voices;
        try { voices = await NativeHttp.GetAsync<JsonElement>(client, "voices", NativeHttp.Bearer(RequiredKey(credentials, Id)), ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or ProviderRequestException or JsonException or OperationCanceledException)
        {
            // An unavailable voice catalog must not hide working transcription or default speech.
            yield break;
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var voice in Array(Property(voices, "voices")))
        {
            var id = String(voice, "id");
            if (string.IsNullOrWhiteSpace(id) || id.Contains('/') || !seen.Add(id)) continue;
            foreach (var speech in catalog.Where(m => m.Type == "speech"))
                yield return new() { Id = $"{speech.Id}/{id}", Type = "speech", OwnedBy = Id, Tags = ["voice"],
                    Name = $"{speech.Name} · {String(voice, "label") ?? id}", Description = String(voice, "kind") };
        }
    }

    public bool IsSpeechModel(string model)
    {
        var parts = model.Split('/');
        return (parts.Length == 1 || parts.Length == 2 && !string.IsNullOrWhiteSpace(parts[1]))
            && models?.Any(m => m.Type == "speech" && m.Id == parts[0]) == true;
    }
    public bool IsTranscriptionModel(string model) => models?.Any(m => m.Type == "transcription" && m.Id == model) == true;

    internal async Task<string> ResolveModelTypeAsync(string model, CancellationToken ct)
    {
        await ModelsAsync(ct);
        if (IsSpeechModel(model)) return "speech";
        if (IsTranscriptionModel(model)) return "transcription";
        throw new ProviderRequestException("Unknown Msingi model for this workspace.", 422);
    }

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeechAsync(request, false, headers, ct);

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeechAsync(request, true, headers, ct);

    private async Task<HttpResponseMessage> SpeechAsync(AudioSpeechRequest request, bool stream, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Input) || request.Input.EnumerateRunes().Count() > 2000)
            throw new ProviderRequestException("Msingi speech requires 1–2000 characters.", 422);
        if (await ResolveModelTypeAsync(request.Model, ct) != "speech") throw new ProviderRequestException("Select a Msingi speech model.", 422);
        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, new HashSet<string>(), legacyMetadata: true);
        var voice = request.Model.Split('/', 2).ElementAtOrDefault(1) ?? request.Voice;
        if (!request.Model.Contains('/') && options.TryGetValue("voice_id", out var selected))
            voice = selected.ValueKind == JsonValueKind.String ? selected.GetString() : throw new ProviderRequestException("voice_id must be a string.", 422);
        var payload = new { text = request.Input, voice_id = string.IsNullOrWhiteSpace(voice) ? null : voice };
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var response = await SendAsync(client, HttpMethod.Post, stream ? "audio/speech/stream" : "audio/speech",
            JsonContent.Create(payload, options: Json), "Bearer", key, headers, ct);
        var format = stream ? "pcm" : "wav";
        if (response.Content.Headers.ContentLength == 0 || !string.Equals(response.Content.Headers.ContentType?.MediaType, "audio/" + format, StringComparison.OrdinalIgnoreCase))
            throw new IOException($"Msingi did not return {format} audio.");
        var captured = HttpSpeechAudio.Headers(response, key, "X-Request-ID", "X-Sample-Rate", "X-Stream-ID");
        int? rate = stream ? 48000 : int.TryParse(captured.GetValueOrDefault("X-Sample-Rate"), out var hz) ? hz : null;
        return HttpSpeechAudio.Take(response, Id, captured, format, rate, stream ? "pcm_s16le" : null);
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (await ResolveModelTypeAsync(model, ct) != "transcription") throw new ProviderRequestException("Select a Msingi transcription model.", 422);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var form = new MultipartFormDataContent();
        AddFile(form, "file", audio, mediaType, fileName);
        using var response = await SendAsync(client, HttpMethod.Post, "audio/transcriptions", form, "Bearer", key, headers, ct);
        var result = await HttpFileTranscription.ReadTextAsync(response, Id, model, key, "duration", ct);
        if (result.Response.Body is JsonElement raw) result.Usage = NativeUsage(raw) ?? result.Usage;
        return result;
    }

    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct) => HttpFileTranscription.StreamAsync(this, request, headers, ct);
}
