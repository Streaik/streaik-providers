using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class MihuAIRegistration
{
    public static IServiceCollection AddMihuAI(this IServiceCollection services)
    {
        AddClient(MihuAIProvider.SpeechClient, "tts");
        AddClient(MihuAIProvider.TranscriptionClient, "stt");
        return services.AddProvider<MihuAIProvider>(MihuAIProvider.Id);

        void AddClient(string name, string service) => ProviderServiceCollectionExtensions.AddClient(services, name, (sp, client) =>
        {
            var region = (sp.RequestSetting(MihuAIProvider.Id, "Region") ?? sp.GetService<IConfiguration>()?["Providers:mihuai:Region"])
                ?.Trim().ToLowerInvariant();
            region = region switch { null or "" or "eu" => "eu", "tr" => "tr", _ => throw new ProviderRequestException("MihuAI Region must be eu or tr.") };
            client.BaseAddress = new Uri($"https://{service}.{region}.mihu.ai/v1/");
        });
    }
}

internal sealed class MihuAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, INativeAudioSpeechProvider, IStreamingSpeechProvider, IRawAudioTranscriptionProvider,
      ITranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "mihuai", SpeechClient = "mihuai-tts", TranscriptionClient = "mihuai-stt";
    private const string Speech = "mihu-ses-v1", Transcription = "umay", TranscriptionPath = "audio/transcriptions";
    private static readonly string[] SpeechHeaders = ["X-Sample-Rate", "X-Language", "X-Voice", "X-Model", "X-Pronunciations"];
    private static readonly HashSet<string> SpeechOptions = new(StringComparer.OrdinalIgnoreCase) { "voice", "speed", "response_format", "instructions" };
    private static readonly HashSet<string> AudioFields = new(StringComparer.OrdinalIgnoreCase) { "model", "audio", "file", "stream" };

    public bool IsSpeechModel(string model) => model == Speech || VoiceFromModel(model) is not null;
    public bool IsTranscriptionModel(string model) => model is Transcription or "whisper-1" or "gpt-4o-transcribe" or "gpt-4o-mini-transcribe"
        or "gpt-transcribe" or "gpt-4o-transcribe-diarize";

    private static string? VoiceFromModel(string model) => model.StartsWith(Speech + "/", StringComparison.Ordinal)
        && NativeVideoMedia.ValidId(model[(Speech.Length + 1)..]) ? model[(Speech.Length + 1)..] : null;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { Length: > 0 } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var speech = clients.CreateClient(SpeechClient);
        using var stt = clients.CreateClient(TranscriptionClient);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in await CatalogAsync(stt, "models", key, ct))
        {
            if (String(row, "id") is not { } id || !IsTranscriptionModel(id) || !seen.Add(id)) continue;
            yield return Describe(row, id, "transcription");
        }
        foreach (var row in await CatalogAsync(speech, "models", key, ct))
        {
            if (String(row, "id") != Speech || !seen.Add(Speech)) continue;
            yield return Describe(row, Speech, "speech");
        }
        if (!seen.Contains(Speech)) yield break;
        foreach (var row in await CatalogAsync(speech, "voices", key, ct))
        {
            var voice = String(row, "id");
            if (!NativeVideoMedia.ValidId(voice) || !seen.Add($"{Speech}/{voice}")) continue;
            yield return new() { Id = $"{Speech}/{voice}", Name = String(row, "name") ?? voice!, Type = "speech", OwnedBy = Id, Tags = ["voice"] };
        }
    }

    private static Model Describe(JsonElement row, string id, string type) => new()
    {
        Id = id, Name = String(row, "name") ?? id, Type = type, OwnedBy = String(row, "owned_by") ?? Id,
        Created = ProviderModelJson.ReadCreated(row), Description = String(row, "description")
    };

    private static async Task<JsonElement.ArrayEnumerator> CatalogAsync(HttpClient client, string path, string key, CancellationToken ct)
    {
        var raw = await NativeHttp.GetAsync<JsonElement>(client, path, headers => headers.Authorization = new("Bearer", key), ct);
        if (Property(raw, "data") is not { ValueKind: JsonValueKind.Array } rows) throw new JsonException($"Missing MihuAI {path} list.");
        return rows.EnumerateArray();
    }

    public Task<HttpResponseMessage> SpeakNativeAsync(string model, JsonElement request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var typed = request.Deserialize<AudioSpeechRequest>(Json) ?? throw new ProviderRequestException("Missing speech request.");
        typed.Model = model;
        return SpeakAsync(typed, headers, ct, native: true);
    }

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct, native: false);

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct, native: false);

    private async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct, bool native)
    {
        var key = RequiredKey(credentials, Id);
        var body = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true, scopedOverrides: SpeechOptions);
        if (VoiceFromModel(request.Model) is { } voice)
        {
            NativeMediaOptions.Set(body, "voice", voice);
            NativeMediaOptions.Set(body, "model", Speech);
        }
        body.Remove("stream");
        if (!native) NativeMediaOptions.Set(body, "stream_format", "audio");
        using var client = clients.CreateClient(SpeechClient);
        using var content = JsonContent.Create(body, options: Json);
        using var upstream = await MediaHttp.SendAsync(client, HttpMethod.Post, "audio/speech", content, "Bearer", key, headers, ct);
        var safeHeaders = NativeHttp.SafeResponseMetadataHeaders(upstream);
        foreach (var name in SpeechHeaders)
            if (upstream.Headers.TryGetValues(name, out var values) && string.Join(", ", values) is var value && !value.Contains(key, StringComparison.Ordinal))
                safeHeaders[name] = value;
        int? rate = int.TryParse(safeHeaders.GetValueOrDefault("X-Sample-Rate"), out var sampleRate) && sampleRate > 0 ? sampleRate : null;
        var audioFormat = upstream.Content.Headers.ContentType?.MediaType switch
        {
            "audio/mpeg" => "mp3", "audio/ogg" => "opus", "audio/wav" or "audio/x-wav" => "wav", "audio/aac" => "aac",
            "audio/flac" => "flac", "audio/pcm" or "application/octet-stream" => "pcm", _ => null
        };
        var result = new SpeechProviderResponse(upstream.Content, NativeMediaOptions.Metadata(Id, new { headers = safeHeaders, sampleRate = rate, audioFormat }))
            { StatusCode = upstream.StatusCode, ResponseHeaders = safeHeaders };
        upstream.Content = null;
        return result;
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = NativeMediaOptions.Read(Id, options, AudioFields, legacyMetadata: true);
        if (language is not null) NativeMediaOptions.Set(body, "language", language);
        if (body.ContainsKey("file_url")) throw new ProviderRequestException("Send a transcription URL or an audio file, not both.");
        using var form = new MultipartFormDataContent();
        foreach (var (name, value) in body)
        {
            if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) continue;
            if (name.EndsWith("[]", StringComparison.Ordinal) && value.ValueKind == JsonValueKind.Array)
                foreach (var item in value.EnumerateArray()) form.Add(new StringContent(item.ToString()), name);
            else form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);
        }
        AddFile(form, "file", audio, mediaType, fileName);
        var format = body.GetValueOrDefault("response_format") is { ValueKind: JsonValueKind.String } valueFormat ? valueFormat.GetString() : null;
        using var upstream = await SubmitAsync(model, form, format, headers, ct);
        var result = await InferenceJob.ReadAsync(upstream, ct);
        return InferenceJob.Transcript(Id, model, language, result);
    }

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var file = request.Files.GetFile("file");
        var hasUrl = !string.IsNullOrWhiteSpace(request["file_url"].FirstOrDefault());
        if (!(hasUrl && request.Files.Count == 0 || !hasUrl && request.Files.Count == 1 && file is { Length: > 0 }))
            throw new ProviderRequestException("Send one audio file or one file_url.");
        using var form = new MultipartFormDataContent();
        foreach (var (name, values) in request)
            if (!name.Equals("model", StringComparison.OrdinalIgnoreCase) && !name.Equals("file", StringComparison.OrdinalIgnoreCase))
                foreach (var value in values) form.Add(new StringContent(value ?? ""), name);
        if (file is not null) AddFile(form, "file", file);
        return await SubmitAsync(model, form, request["response_format"].FirstOrDefault(), headers, ct);
    }

    private async Task<HttpResponseMessage> SubmitAsync(string model, MultipartFormDataContent form, string? format,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = RequiredKey(credentials, Id);
        form.Add(new StringContent(model), "model");
        using var client = clients.CreateClient(TranscriptionClient);
        var response = await MediaHttp.SendAsync(client, HttpMethod.Post, TranscriptionPath, form, "Bearer", key, headers, ct);
        if (response.StatusCode != HttpStatusCode.Accepted) return response;
        using (response)
        {
            var job = await InferenceJob.WaitAsync(client, response, "MihuAI", key, headers,
                id => $"{TranscriptionPath}/{id}", "completed", TimeSpan.FromSeconds(10), ct);
            return InferenceJob.TranscriptResponse(job with { Body = Property(job.Body, "result") }, format);
        }
    }
}
