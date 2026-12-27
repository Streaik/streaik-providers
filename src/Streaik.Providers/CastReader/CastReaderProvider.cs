using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class CastReaderRegistration
{
    public static IServiceCollection AddCastReader(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, CastReaderProvider.Id, "https://voice.castreader.com/v1/");
        return services.AddProvider<CastReaderProvider>(CastReaderProvider.Id, CastReaderProvider.IdempotencyHeader);
    }
}

internal sealed class CastReaderProvider(IHttpClientFactory clients, IProviderCredentials credentials, TimeProvider? timeProvider = null)
    : IModelListingProvider, INativeAudioSpeechProvider, IChatAudioRoutingProvider
{
    internal const string Id = "castreader";
    internal const string IdempotencyHeader = "Idempotency-Key";
    private const int JobLimit = 500;
    private const int AudioLimit = 25 * 1024 * 1024;
    private static readonly TimeSpan JobDeadline = TimeSpan.FromSeconds(600);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "voice", "response_format", "stream_format", "instructions" };
    private static readonly string[] AudioHeaders = ["X-Request-ID", "X-Model-Revision", "X-Voice-Version",
        "X-Billable-Characters", "X-Trial-Characters", "X-Charged-USD", "X-Idempotency-Replayed",
        "X-Result-Expires-At", "X-Timestamps-URL"];

    public bool IsSpeechModel(string model) => model == "clone-v1"; // The current speech schema permits this model ID.
    public bool IsTranscriptionModel(string model) => false;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var auth = NativeHttp.Bearer(key);
        foreach (var model in await ModelsAsync(client, auth, ct))
        {
            if (String(model, "id") is not { Length: > 0 } id) continue;
            var price = Property(model, "price");
            var rate = String(price, "per_million_characters");
            var currency = String(price, "currency");
            var metering = String(price, "metering");
            // ModelPricing is token-based; report the native character rate without relabelling it as tokens.
            var description = rate is not null && currency is not null
                ? $"{rate} {currency.ToUpperInvariant()} per million normalized characters ({metering})." : null;
            yield return new() { Id = id, Name = id, OwnedBy = Id, Type = "speech", Description = description };
        }

        var seenVoices = new HashSet<string>(StringComparer.Ordinal);
        var seenCursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        while (true)
        {
            JsonElement page;
            try
            {
                page = await GetAsync(client, "voices?limit=100" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)), auth, ct);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Forbidden)
            {
                // Speech-only keys can still discover the speech models.
                yield break;
            }
            foreach (var voice in Items(page))
            {
                if (String(voice, "status") != "ready" || String(voice, "id") is not { } id || !ValidVoice(id) || !seenVoices.Add(id)) continue;
                yield return new() { Id = id, Name = String(voice, "name") ?? id, OwnedBy = Id, Type = "voice",
                    Description = String(voice, "description") ?? String(voice, "language"),
                    Created = Property(voice, "created_at") is { ValueKind: JsonValueKind.String } created
                        && created.TryGetDateTimeOffset(out var timestamp) ? timestamp.ToUnixTimeSeconds() : null };
            }
            if (Property(page, "has_more").ValueKind != JsonValueKind.True) yield break;
            cursor = String(page, "next_cursor");
            if (cursor is not { Length: > 0 and <= 512 } || !seenCursors.Add(cursor)) throw new JsonException("Invalid CastReader voice cursor.");
        }
    }

    public Task<HttpResponseMessage> SpeakNativeAsync(string model, JsonElement body, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var request = body.Deserialize<AudioSpeechRequest>(Json) ?? throw new JsonException("Invalid CastReader speech request.");
        request.Model = model;
        return SpeakAsync(request, headers, ct);
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = NativeMediaOptions.Read(Id, request.AdditionalProperties, Reserved);
        if (request.StreamFormat is not (null or "audio") || body.GetValueOrDefault("stream").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.False))
            throw new ProviderRequestException("CastReader returns completed audio, not streaming speech.", 422);
        if (!string.IsNullOrWhiteSpace(request.Instructions)) throw new ProviderRequestException("CastReader does not support speech instructions.", 422);
        var text = ReadString(body, "text") ?? request.Input;
        var voice = ReadString(body, "voice_id") ?? request.Voice;
        if (voice is null || !ValidVoice(voice)) throw new ProviderRequestException("A CastReader voice ID (voice_…) is required.", 422);
        if (text is null) throw new ProviderRequestException("CastReader requires speech text.", 422);
        var length = text.Replace("\r\n", "\n", StringComparison.Ordinal).Normalize(NormalizationForm.FormC).Trim().EnumerateRunes().Count();
        if (length is 0 or > JobLimit)
            throw new ProviderRequestException($"CastReader accepts 1–{JobLimit} normalized Unicode characters.", length == 0 ? 422 : 413);
        var format = ReadString(body, "output_format") ?? request.ResponseFormat switch
        {
            "audio/mpeg" => "mp3", "audio/wav" => "wav", var value => value
        };
        if (format is not (null or "mp3" or "wav")) throw new ProviderRequestException("CastReader supports MP3 and WAV output.", 422);
        NativeMediaOptions.Set(body, "model", request.Model);
        NativeMediaOptions.Set(body, "text", text);
        NativeMediaOptions.Set(body, "voice_id", voice);
        if (format is not null) NativeMediaOptions.Set(body, "output_format", format);
        if (request.Speed is { } speed) body.TryAdd("speed", JsonSerializer.SerializeToElement(speed, Json));

        var suppliedKey = headers.GetValueOrDefault(IdempotencyHeader);
        if (suppliedKey is not null && (suppliedKey.Length is < 8 or > 128
            || suppliedKey.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '.' or ':' or '-'))))
            throw new ProviderRequestException("CastReader requires an Idempotency-Key of 8–128 letters, digits, or _ . : -.");
        var submitHeaders = new Dictionary<string, string> { [IdempotencyHeader] = suppliedKey ?? Guid.NewGuid().ToString("N") };
        var key = RequiredKey(credentials, Id);
        var auth = NativeHttp.Bearer(key);
        using var client = clients.CreateClient(Id);
        var clock = timeProvider ?? TimeProvider.System;
        using var timeout = new CancellationTokenSource(JobDeadline, clock);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        var token = deadline.Token;
        try
        {
            var model = (await ModelsAsync(client, auth, token)).FirstOrDefault(item => String(item, "id") == request.Model);
            if (model.ValueKind == JsonValueKind.Undefined) throw new ProviderRequestException("Unknown CastReader speech model.", 404);
            if (Property(model, "max_characters") is not { ValueKind: JsonValueKind.Number } limit || !limit.TryGetInt32(out var shortLimit) || shortLimit < 0)
                throw new JsonException("CastReader did not return a valid short-request limit.");
            var queued = length > shortLimit;
            using var submit = NativeHttp.Post(queued ? "audio/jobs" : "audio/speech", body, auth, submitHeaders, Json,
                queued ? "application/json" : format == "wav" ? "audio/wav" : "audio/mpeg");
            using var response = await SendAsync(client, submit, token);
            if (!queued) return await ReadAudioAsync(response, key, default, token);
            if (response.StatusCode != HttpStatusCode.Accepted) throw new JsonException("Expected CastReader to accept a queued job.");
            var job = await NativeHttp.ReadAsync<JsonElement>(response, Json, token);
            if (String(job, "id") is not { Length: > 0 and <= 256 } jobId || jobId is "." or ".." || jobId.Any(char.IsControl))
                throw new JsonException("CastReader did not return a valid job ID.");
            var segment = Uri.EscapeDataString(jobId);
            while (String(job, "status") is "queued" or "running" or "blocked" or "cancel_requested")
            {
                await Task.Delay(PollInterval, clock, token);
                job = await GetAsync(client, $"audio/jobs/{segment}", auth, token);
                if (String(job, "id") != jobId) throw new JsonException("CastReader returned a different job ID.");
            }
            var status = String(job, "status");
            if (status is "failed" or "cancelled" or "expired")
            {
                var code = String(job, "errorCode");
                throw new UpstreamHttpException(status switch { "expired" => HttpStatusCode.Gone,
                    "cancelled" => HttpStatusCode.Conflict, _ => HttpStatusCode.BadGateway },
                    $"CastReader speech job {status} without complete audio.")
                {
                    NativeCode = code is { Length: > 0 and <= 100 } && code.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')
                        && !code.Contains(key, StringComparison.Ordinal) ? code : null
                };
            }
            if (status != "succeeded") throw new JsonException("Unknown CastReader speech job status.");
            using var download = new HttpRequestMessage(HttpMethod.Get, $"jobs/{segment}/audio");
            auth(download.Headers);
            using var audio = await SendAsync(client, download, token);
            return await ReadAudioAsync(audio, key, job, token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ProviderRequestException("CastReader did not return audio in time. If you supplied an Idempotency-Key, reuse it for the same request.", 504);
        }
    }

    private static async Task<SpeechProviderResponse> ReadAudioAsync(HttpResponseMessage upstream, string key, JsonElement job, CancellationToken ct)
    {
        var mediaType = upstream.Content.Headers.ContentType?.MediaType;
        if (upstream.StatusCode != HttpStatusCode.OK || mediaType is not ("audio/mpeg" or "audio/wav"))
            throw new IOException("CastReader did not return complete MP3 or WAV audio.");
        if (upstream.Content.Headers.ContentLength > AudioLimit) throw new ProviderRequestException("CastReader audio exceeds the inline size limit.", 413);
        await using var stream = await upstream.Content.ReadAsStreamAsync(ct);
        var bytes = await BoundedBytesAsync(stream, AudioLimit, ct);
        if (bytes.Count == 0) throw new IOException("CastReader returned empty audio.");
        var headers = HttpSpeechAudio.Headers(upstream, key, AudioHeaders);
        var usage = new Dictionary<string, object>();
        AddCharacters("billable_characters", "X-Billable-Characters", "billableCharacters");
        AddCharacters("trial_characters", "X-Trial-Characters", "trialCharacters");
        if (headers.GetValueOrDefault("X-Charged-USD") is { } charged) usage["charged_usd"] = charged;
        if (String(job, "chargedMicrousd") is { } micros) usage["charged_microusd"] = micros;
        var result = new SpeechProviderResponse(new ByteArrayContent(bytes.Array!, bytes.Offset, bytes.Count),
            NativeMediaOptions.Metadata(Id, new { audioFormat = mediaType == "audio/wav" ? "wav" : "mp3", usage,
                job_id = String(job, "id"), headers }))
        {
            ResponseHeaders = headers,
            ResponseBody = job.ValueKind == JsonValueKind.Object ? NativeMediaOptions.SafeResult(job, key) : null
        };
        result.Content.Headers.ContentType = upstream.Content.Headers.ContentType;
        result.Headers.CacheControl = new() { Private = true, NoStore = true };
        return result;

        void AddCharacters(string name, string header, string field)
        {
            if (long.TryParse(headers.GetValueOrDefault(header), NumberStyles.None, CultureInfo.InvariantCulture, out var count)) usage[name] = count;
            else if (Property(job, field) is { ValueKind: JsonValueKind.Number } number) usage[name] = number;
        }
    }

    internal static decimal? ReportedCost(JsonElement native)
    {
        var usage = Property(native, "usage");
        if (decimal.TryParse(String(usage, "charged_usd"), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out var dollars)) return dollars;
        return decimal.TryParse(String(usage, "charged_microusd"), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var micros)
            ? micros / 1_000_000m : null;
    }

    private static async Task<JsonElement[]> ModelsAsync(HttpClient client, Action<HttpRequestHeaders> auth, CancellationToken ct)
        => Items(await GetAsync(client, "models", auth, ct)).ToArray();

    private static JsonElement.ArrayEnumerator Items(JsonElement body)
        => Property(body, "data") is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray()
            : throw new JsonException("Invalid CastReader catalog response.");

    private static async Task<JsonElement> GetAsync(HttpClient client, string path, Action<HttpRequestHeaders> auth, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        auth(request.Headers);
        using var response = await SendAsync(client, request, ct);
        return await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
    }

    private static Task<HttpResponseMessage> SendAsync(HttpClient client, HttpRequestMessage request, CancellationToken ct)
        => NativeHttp.SendAsync(client, request, ct, errorCode: body => String(Property(body, "error"), "code"));

    private static string? ReadString(Dictionary<string, JsonElement> body, string name) => body.GetValueOrDefault(name) switch
    {
        { ValueKind: JsonValueKind.Undefined } => null,
        { ValueKind: JsonValueKind.String } value => value.GetString(),
        _ => throw new ProviderRequestException($"CastReader {name} must be a string.", 422)
    };

    private static bool ValidVoice(string id) => id is { Length: >= 7 and <= 106 } && id.StartsWith("voice_", StringComparison.Ordinal)
        && id.AsSpan(6).IndexOfAnyExcept("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_-") < 0;
}
