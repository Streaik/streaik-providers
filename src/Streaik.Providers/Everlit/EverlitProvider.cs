using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class EverlitRegistration
{
    public static IServiceCollection AddEverlit(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, EverlitProvider.Id, "https://api.everlit.audio/v1/");
        PublicMediaDelivery.AddClient(services, EverlitProvider.Assets);
        return services.AddProvider<EverlitProvider>(EverlitProvider.Id, "Idempotency-Key");
    }
}

internal sealed class EverlitProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, ISpeechProvider, IChatAudioRoutingProvider
{
    internal const string Id = "everlit", Assets = "everlit-assets";
    private const string Speech = "speech";
    private static readonly HashSet<string> Fields = new(StringComparer.Ordinal)
        { "language", "bitrate", "paragraph_pause", "pronunciations", "callback_url", "metadata", "speed", "format", "response_format", "voice" };
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase) { "model", "input", "text", "instructions", "stream_format" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        var path = "voices?limit=200";
        for (var page = 0; page < 100; page++)
        {
            var result = await NativeHttp.GetAsync<JsonElement>(client, path, NativeHttp.Bearer(key), ct);
            var rows = Property(result, "data");
            if (rows.ValueKind != JsonValueKind.Array) throw new JsonException("Everlit did not return a voice list.");
            string? cursor = null;
            foreach (var row in rows.EnumerateArray())
            {
                cursor = String(row, "id");
                if (!ValidSegment(cursor) || !seen.Add(cursor!) || String(row, "status") == "removed") continue;
                var name = String(row, "name") ?? cursor!;
                var clone = String(row, "owned_by") == "publisher";
                var languages = Array(Property(row, "languages")).Where(value => value.ValueKind == JsonValueKind.String)
                    .Select(value => value.GetString()).OfType<string>().ToArray();
                var details = new[] { String(row, "style"), languages.Length == 0 ? String(row, "language") : string.Join(", ", languages) }
                    .Where(value => !string.IsNullOrWhiteSpace(value));
                yield return new() { Id = $"{Speech}/{cursor}", Name = clone ? $"{name} (clone)" : name, Type = "speech",
                    OwnedBy = clone ? "publisher" : "Everlit", Description = string.Join(" · ", details), Tags = ["voice"] };
            }
            if (Property(result, "has_more").ValueKind != JsonValueKind.True) yield break;
            if (string.IsNullOrWhiteSpace(cursor) || !cursors.Add(cursor)) throw new JsonException("Invalid Everlit voice cursor.");
            path = "voices?limit=200&starting_after=" + Uri.EscapeDataString(cursor);
        }
        throw new JsonException("Everlit voice discovery exceeded its page limit.");
    }

    public bool IsSpeechModel(string model) => model == Speech || VoiceFromModel(model) is not null;
    public bool IsTranscriptionModel(string model) => false;

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("Unknown Everlit speech model.", 404);
        var options = Read(Id, request.AdditionalProperties, Reserved);
        if (request.StreamFormat == "sse" || options.GetValueOrDefault("stream").ValueKind == JsonValueKind.True)
            throw new ProviderRequestException("Everlit returns completed speech files, not speech SSE.", 422);
        var voice = VoiceFromModel(request.Model) ?? request.Voice ?? StringOption(options, "voice");
        if (string.IsNullOrWhiteSpace(voice)) throw new ProviderRequestException("Choose an Everlit voice.", 422);
        var format = NormalizeFormat(StringOption(options, "format") ?? request.ResponseFormat ?? StringOption(options, "response_format") ?? "mp3");
        var body = options.Where(field => Fields.Contains(field.Key)).ToDictionary();
        body.Remove("response_format");
        Set(body, "text", request.Input);
        Set(body, "voice", voice);
        Set(body, "format", format);
        if (request.Speed is { } speed) NativeVideoMedia.Default(body, "speed", speed);

        var key = RequiredKey(credentials, Id);
        var idempotency = headers.FirstOrDefault(pair => pair.Key.Equals("Idempotency-Key", StringComparison.OrdinalIgnoreCase)).Value;
        if (idempotency is not null && (string.IsNullOrWhiteSpace(idempotency) || idempotency.Length > 255 || idempotency.Any(char.IsControl)))
            throw new ProviderRequestException("Invalid Everlit Idempotency-Key.", 422);
        using var client = clients.CreateClient(Id);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var token = deadline.Token;
        string? jobId = null;
        try
        {
            JsonElement job;
            TimeSpan delay;
            using (var submit = NativeHttp.Post(Speech, body, NativeHttp.Bearer(key),
                idempotency is null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["Idempotency-Key"] = idempotency }, Json, "application/json"))
            using (var created = await NativeHttp.SendAsync(client, submit, token))
            {
                job = await NativeHttp.ReadAsync<JsonElement>(created, Json, token);
                delay = PollDelay(created, 250);
            }
            if (String(job, "id") is not { } id || !NativeVideoMedia.ValidId(id)) throw new JsonException("Everlit did not return a valid speech job ID.");
            jobId = id;
            var path = $"{Speech}/{Uri.EscapeDataString(id)}";
            var backoff = 250;
            while (String(job, "status") is "queued" or "processing")
            {
                await Task.Delay(delay, token);
                using var poll = new HttpRequestMessage(HttpMethod.Get, path);
                poll.Headers.Authorization = new("Bearer", key);
                using var response = await client.SendAsync(poll, HttpCompletionOption.ResponseHeadersRead, token);
                backoff = Math.Min(4000, backoff * 2);
                delay = PollDelay(response, backoff);
                if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable) continue;
                await NativeHttp.EnsureSuccessAsync(response, poll, client.DefaultRequestHeaders, token);
                job = await NativeHttp.ReadAsync<JsonElement>(response, Json, token);
                if (!string.Equals(String(job, "id"), id, StringComparison.Ordinal)) throw new JsonException("Everlit returned a different speech job ID.");
            }
            switch (String(job, "status"))
            {
                case "succeeded": break;
                case "deleted": case "expired": throw new ProviderRequestException($"Everlit speech job {id} no longer has audio.", 410);
                case "failed":
                    var message = ProviderErrorText.Sanitize(String(Property(job, "error"), "message") ?? "", [key]);
                    throw new ProviderRequestException($"Everlit speech job {id} failed." + (message is null ? "" : $" {message}"), 502);
                default: throw new JsonException("Unknown Everlit speech job status.");
            }

            // Use the documented API-origin path, not URLs in the job body. Only storage gets the signed redirect.
            using var audio = new HttpRequestMessage(HttpMethod.Get, path + "/audio");
            audio.Headers.Authorization = new("Bearer", key);
            using var redirect = await client.SendAsync(audio, HttpCompletionOption.ResponseHeadersRead, token);
            if (redirect.StatusCode != HttpStatusCode.Found)
            {
                await NativeHttp.EnsureSuccessAsync(redirect, audio, client.DefaultRequestHeaders, token);
                throw new IOException("Everlit did not return the expected audio redirect.");
            }
            var location = redirect.Headers.Location;
            if (location is not { IsAbsoluteUri: true }) throw new IOException("Everlit did not return a storage URL.");
            format = String(job, "format") is { } actual ? NormalizeFormat(actual) : format;
            var expected = format switch { "wav" => "audio/wav", "opus" => "audio/ogg", _ => "audio/mpeg" };
            using var assets = clients.CreateClient(Assets);
            var (data, mime) = await PublicMediaDelivery.DownloadAsync(assets, location.AbsoluteUri, expected, 25 * 1024 * 1024, token);
            if (mime != expected && (format, mime) is not (("wav", "audio/x-wav") or ("mp3", "audio/mp3") or ("opus", "audio/opus")))
                throw new IOException("Everlit returned an unexpected speech format.");
            var safe = Copy(SafeResult(job, key, String(job, "download_url")))!.AsObject();
            safe.Remove("download_url");
            safe.Remove("audio_url");
            safe.Remove("callback_url");
            var result = JsonSerializer.SerializeToElement(safe, Json);
            return new SpeechProviderResponse(new ByteArrayContent(Convert.FromBase64String(data)) { Headers = { ContentType = new(mime) } },
                Metadata(Id, new { audioFormat = format, job = result })) { ResponseBody = result };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new ProviderRequestException(jobId is null ? "Everlit speech timed out." : $"Everlit speech job {jobId} timed out.", 504);
        }
    }

    private static TimeSpan PollDelay(HttpResponseMessage response, int fallbackMs)
    {
        var hint = response.Headers.RetryAfter;
        var delay = hint?.Delta ?? (hint?.Date is { } date ? date - DateTimeOffset.UtcNow : TimeSpan.Zero);
        return TimeSpan.FromMilliseconds(Math.Max(fallbackMs, delay.TotalMilliseconds));
    }

    private static string NormalizeFormat(string format) => format switch
    {
        "mp3" or "audio/mpeg" => "mp3", "wav" or "audio/wav" => "wav", "opus" or "ogg" or "audio/ogg" => "opus",
        _ => throw new ProviderRequestException("Everlit supports MP3, WAV, or Opus speech.", 422)
    };

    private static string? VoiceFromModel(string model) => model.StartsWith(Speech + "/", StringComparison.Ordinal)
        && ValidSegment(model[(Speech.Length + 1)..]) ? model[(Speech.Length + 1)..] : null;

    private static bool ValidSegment(string? value) => value is { Length: > 0 and <= 256 } && value is not ("." or "..")
        && !string.IsNullOrWhiteSpace(value) && !value.Any(ch => ch is '/' or '\\' || char.IsControl(ch));
}
