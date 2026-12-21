using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Catalog;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class MenaVoiceRegistration
{
    public static IServiceCollection AddMenaVoice(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, MenaVoiceProvider.Id, "https://api.menavoice.ai/api/");
        return services.AddProvider<MenaVoiceProvider>(MenaVoiceProvider.Id);
    }
}

internal sealed class MenaVoiceProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, ISpeechProvider, ITranscriptionProvider, INativeAudioTranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "menavoice";
    private const string SpeechToText = "speech-to-text";
    private const int UploadLimit = 25 * 1024 * 1024;
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "quality", "voice", "language", "speed", "stream", "stream_format", "output_format", "response_format", "instructions" };
    private static readonly HashSet<string> TranscriptionControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "file", "audio", "mimeType", "stream", "response_format" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var key = credentials.GetApiKey(Id);
        if (string.IsNullOrWhiteSpace(key)) yield break;
        var pricing = ProviderCatalog.ReadPricing(Id);
        var studioModels = new List<Model>();
        await foreach (var model in StaticModelListing.ListAsync(Id, key, ct))
        {
            model.Pricing ??= pricing?[$"{Id}/{model.Id}"]?["pricing"]?.Deserialize<ModelPricing>(Json);
            if (IsStudioQuality(model.Id)) studioModels.Add(model);
            yield return model;
        }

        using var client = clients.CreateClient(Id);
        var catalog = await NativeHttp.GetAsync<JsonElement>(client, "tts/voices", _ => { }, ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var voice in Array(Property(catalog, "voices")))
        {
            if (String(voice, "id") is not { Length: > 0 } id || string.IsNullOrWhiteSpace(id) || id.Contains('/') || !seen.Add(id)) continue;
            var name = String(voice, "nameEn") ?? String(voice, "nameAr") ?? id;
            foreach (var model in studioModels)
                yield return new() { Id = $"{model.Id}/{id}", Type = "speech", Tags = ["voice"], OwnedBy = model.OwnedBy,
                    Name = $"{model.Name} · {name}", Description = String(voice, "descEn") ?? String(voice, "descAr"), Pricing = model.Pricing };
        }
    }

    private static bool IsStudioQuality(string quality) => quality is "flash" or "pro" or "v2";

    public bool IsSpeechModel(string model) => model.Split('/') switch
    {
        [var quality] => IsStudioQuality(quality) || quality == "clone",
        [var quality, { Length: > 0 }] => IsStudioQuality(quality) || quality == "clone",
        _ => false
    };

    public bool IsTranscriptionModel(string model) => model == SpeechToText;

    private static Action<HttpRequestHeaders> Auth(string key) => headers => headers.Add("x-api-key", key);

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("Unknown MenaVoice speech model.");
        if (request.StreamFormat is not (null or "audio")) throw new ProviderRequestException("MenaVoice does not stream speech.", 422);
        if (request.ResponseFormat is not (null or "mp3" or "audio/mpeg")) throw new ProviderRequestException("MenaVoice only returns MP3 audio.", 422);

        var fields = NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechControls, legacyMetadata: true);
        var model = request.Model.Split('/', 2);
        var nativeVoice = fields.GetValueOrDefault("voiceId");
        var voice = model.Length == 2 ? model[1] : request.Voice ?? (nativeVoice.ValueKind == JsonValueKind.String ? nativeVoice.GetString() : null);
        if (model[0] == "clone" && string.IsNullOrWhiteSpace(voice)) throw new ProviderRequestException("MenaVoice Clone requires a library voice ID.");
        if (voice is not null) NativeMediaOptions.Set(fields, "voiceId", voice);
        NativeMediaOptions.Set(fields, "quality", model[0]);

        if (fields.GetValueOrDefault("segments").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            fields.Remove("text");
        else if (!string.IsNullOrWhiteSpace(request.Input)) NativeMediaOptions.Set(fields, "text", request.Input);
        else if (fields.GetValueOrDefault("text").ValueKind != JsonValueKind.String)
            throw new ProviderRequestException("MenaVoice speech requires text or dialogue segments.");

        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var outgoing = NativeHttp.Post("tts", fields, Auth(key), headers, Json, "application/json");
        using var response = await NativeHttp.SendAsync(client, outgoing, ct);
        var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        if (String(body, "audio") is not { Length: > 0 } data || String(body, "mimeType") != "audio/mpeg")
            throw new JsonException("MenaVoice returned no MP3 audio.");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(data); }
        catch (FormatException error) { throw new JsonException("MenaVoice returned invalid base64 audio.", error); }
        if (bytes.Length == 0) throw new JsonException("MenaVoice returned empty audio.");
        var audio = new ByteArrayContent(bytes);
        audio.Headers.ContentType = new("audio/mpeg");
        var metadata = ToObject(body);
        metadata.Remove("audio");
        var safe = NativeMediaOptions.SafeResult(JsonSerializer.SerializeToElement(metadata, Json), key);
        return new SpeechProviderResponse(audio, NativeMediaOptions.Metadata(Id, safe))
        {
            ResponseBody = safe, ResponseHeaders = NativeHttp.SafeResponseMetadataHeaders(response)
        };
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Unknown MenaVoice transcription model.");
        var fields = NativeMediaOptions.Read(Id, options, TranscriptionControls, legacyMetadata: true);
        using var form = new MultipartFormDataContent();
        if (!audio.CanSeek) audio = new MemoryStream(Convert.FromBase64String(await BoundedBase64Async(audio, UploadLimit, ct)), writable: false);
        var length = audio.Length - audio.Position;
        if (length == 0) throw new ProviderRequestException("Expected a nonempty audio file.");
        if (length > UploadLimit) throw new ProviderRequestException("MenaVoice limits audio files to 25 MB.", 413);
        AddFile(form, "audio", audio, mediaType, fileName);
        if (!string.IsNullOrWhiteSpace(language)) NativeMediaOptions.Set(fields, "language", language);
        AddFields(form, ToObject(fields));

        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var outgoing = new HttpRequestMessage(HttpMethod.Post, "stt/transcribe") { Content = form };
        Auth(key)(outgoing.Headers);
        NativeHttp.ApplyHeaders(outgoing, headers);
        using var response = await NativeHttp.SendAsync(client, outgoing, ct);
        var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var text = String(body, "text") ?? throw new JsonException("MenaVoice returned no transcription text.");
        var safe = NativeMediaOptions.SafeResult(body, key);
        return new() { Text = text, ProviderMetadata = NativeMediaOptions.Metadata(Id, safe),
            Response = new() { Timestamp = DateTime.UtcNow, Body = safe, Headers = NativeHttp.SafeResponseMetadataHeaders(response) } };
    }

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var format = request["response_format"].ToString();
        if (format is not ("" or "json" or "text" or "verbose_json")) throw new ProviderRequestException("MenaVoice does not return caption timestamps.", 422);
        if (request["stream"].ToString() is not ("" or "false")) throw new ProviderRequestException("MenaVoice does not stream transcription.", 422);
        var file = request.Files.GetFile("file") ?? throw new ProviderRequestException("Expected an audio file.");
        var fields = request.Where(field => !TranscriptionControls.Contains(field.Key)).ToDictionary(field => field.Key,
            field => JsonSerializer.SerializeToElement(field.Value.ToString()), StringComparer.Ordinal);
        await using var audio = file.OpenReadStream();
        var result = await TranscribeAsync(model, audio, file.ContentType, file.FileName, null, fields, headers, ct);
        return new(HttpStatusCode.OK) { Content = format == "text" ? new StringContent(result.Text, Encoding.UTF8, "text/plain")
            : new StringContent(result.ProviderMetadata![Id].GetRawText(), Encoding.UTF8, "application/json") };
    }
}
