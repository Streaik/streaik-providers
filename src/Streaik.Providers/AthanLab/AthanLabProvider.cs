using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class AthanLabRegistration
{
    public static IServiceCollection AddAthanLab(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, AthanLabProvider.Id, "https://api.athanlab.com/api/v1/");
        return services.AddProvider<AthanLabProvider>(AthanLabProvider.Id, "Idempotency-Key");
    }
}

internal sealed class AthanLabProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, ISpeechProvider, IChatAudioRoutingProvider
{
    internal const string Id = "athanlab";
    private const string KeyHeader = "X-API-Key", Idempotency = "Idempotency-Key";
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase) { "text", "model", "input", "stream" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { Length: > 0 } key) yield break;
        using var client = clients.CreateClient(Id);
        var catalog = await NativeHttp.GetAsync<JsonElement>(client, "voices", h => h.Add(KeyHeader, key), ct);
        var defaultVoice = String(catalog, "default_voice_id");
        yield return new() { Id = "tts", Type = "speech", Name = "AthanLab Myanmar", OwnedBy = Id, Description = defaultVoice };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in Array(Property(catalog, "data")))
        {
            if (String(row, "id") is not { } voice || !ValidVoice(voice) || !seen.Add(voice)) continue;
            var label = voice == defaultVoice || Property(row, "is_default").ValueKind == JsonValueKind.True ? " (default)" : "";
            yield return new() { Id = $"tts/{voice}", Type = "speech", Name = (String(row, "name") ?? voice) + label,
                OwnedBy = String(row, "source") ?? Id, Description = String(row, "category"), Tags = ["voice"] };
        }
    }

    private static bool ValidVoice(string voice) => voice.Length is > 0 and <= 128 && NativeVideoMedia.ValidId(voice);
    public bool IsSpeechModel(string model) => model == "tts" || model.Split('/') is ["tts", var voice] && ValidVoice(voice);
    public bool IsTranscriptionModel(string model) => false;

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("Unknown AthanLab speech model.", 422);
        if (request.Input is not { Length: > 0 and <= 5000 }) throw new ProviderRequestException("AthanLab accepts 1–5000 UTF-16 code units.", 422);
        var options = Read(Id, request.AdditionalProperties, Controls);
        if (options.TryGetValue("dry_run", out var dryRun) && dryRun.ValueKind != JsonValueKind.False)
            throw new ProviderRequestException("AthanLab quotes do not produce audio.", 422);
        var body = new Dictionary<string, JsonElement>();
        Set(body, "text", request.Input);
        var voice = request.Model == "tts" ? StringOption(options, "voice_id") ?? request.Voice ?? StringOption(options, "voice") : request.Model[4..];
        if (voice is not null) Set(body, "voice_id", voice);
        var format = (StringOption(options, "output_format") ?? request.ResponseFormat ?? StringOption(options, "response_format") ?? "mp3") switch
        {
            "mp3" or "audio/mpeg" => "mp3", "wav" or "audio/wav" => "wav",
            _ => throw new ProviderRequestException("AthanLab supports MP3 and WAV.", 422)
        };
        Set(body, "output_format", format);
        foreach (var name in new[] { "number_mode", "metadata" })
            if (options.TryGetValue(name, out var value)) body[name] = value;

        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var submit = NativeHttp.Post("speech", body, h => h.Add(KeyHeader, key), headers, Json, "application/json");
        if (!submit.Headers.Contains(Idempotency))
            submit.Headers.Add(Idempotency, StringOption(options, "idempotency_key") ?? Guid.NewGuid().ToString());
        using var accepted = await NativeHttp.SendAsync(client, submit, ct, errorCode: raw => String(Property(raw, "error"), "code"));
        var job = await NativeHttp.ReadAsync<JsonElement>(accepted, Json, ct);
        if (String(job, "id") is not { Length: 32 } id || !id.All(char.IsAsciiHexDigitLower)) throw new JsonException("Invalid AthanLab job ID.");
        var route = $"/api/v1/speech/{id}";
        if (accepted.Headers.Location is { } location && location.OriginalString != route) throw new JsonException("Unexpected AthanLab job location.");
        var replay = accepted.Headers.TryGetValues("Idempotent-Replayed", out var values) && values.Contains("true");
        if (String(job, "status") == "processing")
        {
            try
            {
                var final = await InferenceJob.WaitAsync(client, accepted, Id, key, new Dictionary<string, string>(), route, "succeeded",
                    TimeSpan.FromSeconds(2), ct, apiKeyHeader: KeyHeader, requireStatus: true, waitLimit: TimeSpan.FromMinutes(45),
                    maximumInterval: TimeSpan.FromSeconds(10), failure: raw => Failure(raw, key));
                job = final.Body;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested && !replay)
            {
                // Cancel only a job we just created, never a caller's replay of an existing job.
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                using var cancel = new HttpRequestMessage(HttpMethod.Post, route + "/cancel");
                cancel.Headers.Add(KeyHeader, key);
                try { using var ignored = await client.SendAsync(cancel, cleanup.Token); }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { }
                throw;
            }
        }
        if (String(job, "status") != "succeeded") throw Failure(job, key);
        var audio = Property(job, "audio");
        if (String(job, "id") != id || String(audio, "url") != route + "/audio") throw new JsonException("Invalid AthanLab audio location.");
        using var download = new HttpRequestMessage(HttpMethod.Get, route + "/audio");
        download.Headers.Add(KeyHeader, key);
        using var response = await NativeHttp.SendAsync(client, download, ct);
        if (response.Content.Headers.ContentType?.MediaType is not ("audio/mpeg" or "audio/wav") || response.Content.Headers.ContentLength == 0)
            throw new IOException("AthanLab did not return MP3 or WAV audio.");
        var safe = ToObject(SafeResult(job, key));
        safe.Remove("balance");
        var result = new SpeechProviderResponse(response.Content, Metadata(Id, new { response = safe, usage = safe["usage"],
            audioFormat = String(audio, "format") ?? format, idempotent_replayed = replay }))
        {
            ResponseBody = safe, Usage = NativeUsage(job), ResponseHeaders = HttpSpeechAudio.Headers(accepted, key, "Idempotent-Replayed")
        };
        response.Content = null;
        return result;
    }

    private static ProviderRequestException Failure(JsonElement job, string key)
        => new(NativeVideoMedia.Failure(job, key, "AthanLab speech failed or was cancelled."), 502);
}
