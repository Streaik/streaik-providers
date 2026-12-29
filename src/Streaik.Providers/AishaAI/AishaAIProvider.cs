using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class AishaAIRegistration
{
    public static IServiceCollection AddAishaAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, AishaAIProvider.Id, (_, client) =>
        {
            client.BaseAddress = new Uri("https://back.aisha.group/");
            client.Timeout = TimeSpan.FromMinutes(10);
        });
        return services.AddProvider<AishaAIProvider>(AishaAIProvider.Id);
    }
}

internal sealed class AishaAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, ISpeechProvider, ITranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "aishaai";
    private const string KeyHeader = "X-Api-Key", Gulnoza = "Gulnoza";
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase) { "model", "audio", "file", "input", "transcript" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id))) yield break;
        yield return new() { Id = "tts", Name = "AishaAI Speech", Type = "speech", OwnedBy = Id };
        yield return new() { Id = "tts/uz/Gulnoza", Name = "Gulnoza (Uzbek)", Type = "speech", OwnedBy = Id, Tags = ["voice"] };
        yield return new() { Id = "tts/en", Name = "AishaAI English", Type = "speech", OwnedBy = Id };
        yield return new() { Id = "tts/ru", Name = "AishaAI Russian", Type = "speech", OwnedBy = Id };
        yield return new() { Id = "stt/v1", Name = "AishaAI Short Audio", Type = "transcription", OwnedBy = Id };
        yield return new() { Id = "stt/v2", Name = "AishaAI Long Audio", Type = "transcription", OwnedBy = Id };
        await Task.CompletedTask;
    }

    public bool IsSpeechModel(string model) => model is "tts" or "tts/uz/Gulnoza" or "tts/en" or "tts/ru";
    public bool IsTranscriptionModel(string model) => model is "stt/v1" or "stt/v2";

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("Unknown AishaAI speech model.", 422);
        var options = Read(Id, request.AdditionalProperties, Controls);
        var language = request.Model == "tts" ? StringOption(options, "language") ?? "uz" : request.Model.Split('/')[1];
        using var form = new MultipartFormDataContent();
        Add(form, "transcript", request.Input);
        Add(form, "language", language);
        if (StringOption(options, "webhook_notification_url") is { } webhook) Add(form, "webhook_notification_url", webhook);
        var voice = options.TryGetValue("voice_id", out var custom) ? custom.ToString() : request.Voice ?? StringOption(options, "voice");
        if (voice is not null and not Gulnoza)
        {
            if (!long.TryParse(voice, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                throw new ProviderRequestException("Use Gulnoza or a numeric AishaAI voice ID.", 422);
            Add(form, "voice_id", voice);
        }
        else if (language == "uz")
        {
            Add(form, "model", Gulnoza);
            if (StringOption(options, "mood") is { } mood) Add(form, "mood", mood);
        }
        if (language == "uz")
        {
            if (options.TryGetValue("speed", out var speed)) Add(form, "speed", speed.ToString());
            else if (request.Speed is { } rate) Add(form, "speed", rate.ToString(CultureInfo.InvariantCulture));
        }

        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var response = await PostAsync(client, "api/v1/tts/post/", form, language, key, ct);
        var result = await CompleteAsync(client, response, response.StatusCode == HttpStatusCode.Accepted, true, key, headers, ct);
        var path = String(result.Body, "audio_path");
        if (path is null || !path.StartsWith("/media/", StringComparison.Ordinal) || path.Contains('\\')
            || !Uri.TryCreate(client.BaseAddress, path, out var uri) || !client.BaseAddress!.IsBaseOf(uri)
            || !uri.AbsolutePath.StartsWith("/media/", StringComparison.Ordinal)) throw new JsonException("Invalid AishaAI audio path.");
        using var download = new HttpRequestMessage(HttpMethod.Get, uri);
        download.Headers.Add(KeyHeader, key);
        using var audio = await NativeHttp.SendAsync(client, download, ct);
        if (audio.Content.Headers.ContentType?.MediaType is not ("audio/wav" or "audio/x-wav" or "application/octet-stream") || audio.Content.Headers.ContentLength == 0)
            throw new IOException("AishaAI did not return WAV audio.");
        audio.Content.Headers.ContentType = new("audio/wav");
        var usage = NativeUsage(result.Body) ?? UsageCounts(result.Body, "characters");
        var speech = new SpeechProviderResponse(audio.Content, Metadata(Id, new { response = result.Body, usage, audioFormat = "wav" }))
            { ResponseBody = result.Body, ResponseHeaders = result.Headers, Usage = usage };
        audio.Content = null;
        return speech;
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Use AishaAI stt/v1 or stt/v2.", 422);
        var fields = Read(Id, options, Controls);
        var longAudio = model == "stt/v2";
        language ??= StringOption(fields, "language") ?? "uz";
        using var form = new MultipartFormDataContent();
        AddFile(form, "audio", audio, mediaType, fileName);
        Add(form, "language", language);
        if (StringOption(fields, "title") is { } title) Add(form, "title", title);
        foreach (var name in new[] { "has_diarization", "has_offset", "is_summary", "is_meeting" })
        {
            if (name == "is_meeting" && !longAudio || !fields.TryGetValue(name, out var flag)) continue;
            Add(form, name, flag.ToString().ToLowerInvariant());
        }
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var response = await PostAsync(client, longAudio ? "api/v2/stt/post/" : "api/v1/stt/post/", form, language, key, ct);
        var result = await CompleteAsync(client, response, longAudio, false, key, headers, ct);
        var body = ToObject(result.Body);
        body["text"] = String(result.Body, "transcript") ?? throw new JsonException("Missing AishaAI transcript.");
        return InferenceJob.Transcript(Id, model, language, result with { Body = JsonSerializer.SerializeToElement(body, Json) });
    }

    private static void Add(MultipartFormDataContent form, string name, string value) => form.Add(new StringContent(value), name);

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, HttpContent form, string language, string key, CancellationToken ct)
    {
        if (language is not ("uz" or "en" or "ru")) throw new ProviderRequestException("AishaAI supports uz, en and ru.", 422);
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = form };
        request.Headers.Add(KeyHeader, key);
        request.Headers.Add("Accept-Language", language);
        return await NativeHttp.SendAsync(client, request, ct);
    }

    private static async Task<InferenceJob.Snapshot> CompleteAsync(HttpClient client, HttpResponseMessage response, bool queued, bool speech,
        string key, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var result = await InferenceJob.ReadAsync(response, ct);
        var initial = result.Body;
        if (String(initial, "status") == "FAILED") throw new ProviderRequestException("AishaAI inference failed.", 502);
        if (queued && String(initial, "status") != "SUCCESS")
        {
            if (Property(initial, "id") is not { ValueKind: JsonValueKind.Number } record || !record.TryGetInt64(out var id) || id <= 0)
                throw new JsonException("Missing AishaAI record ID.");
            var path = speech ? $"api/v1/tts/status/{id}/" : $"api/v2/stt/get/{id}/";
            result = await InferenceJob.WaitAsync(client, response, Id, key, headers, path, "success", TimeSpan.FromSeconds(1), ct,
                apiKeyHeader: KeyHeader, requireStatus: true, waitLimit: TimeSpan.FromMinutes(60), maximumInterval: TimeSpan.FromSeconds(10));
            if (Property(result.Body, "id").GetInt64() != id) throw new JsonException("Mismatched AishaAI record ID.");
            var final = ToObject(result.Body);
            if (String(initial, "task_id") is { } task) final.TryAdd("task_id", task);
            result = result with { Body = JsonSerializer.SerializeToElement(final, Json) };
        }
        return result with { Body = SafeResult(result.Body, key) };
    }
}
