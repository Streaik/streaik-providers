using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class LynxTtsRegistration
{
    public static IServiceCollection AddLynxTts(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, LynxTtsProvider.Id, "https://lynxtts.com/api/");
        return services.AddProvider<LynxTtsProvider>(LynxTtsProvider.Id, "Idempotency-Key");
    }
}

internal sealed class LynxTtsProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, ISpeechProvider, IChatAudioRoutingProvider
{
    internal const string Id = "lynxtts";
    private const int AudioLimit = 32 * 1024 * 1024;
    private const int MaxAttempts = 4;
    private const int MaxPolls = 120;
    private static readonly TimeSpan JobTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
    private static readonly HashSet<string> SpeechFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "voice", "response_format", "stream_format", "stream", "instructions" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var projects = await ProjectsAsync(client, key, ct);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var project in projects)
            if (ids.Add(project.Key)) yield return new() { Id = project.Key, Name = project.Value.Name, Type = "speech", OwnedBy = Id };
        if (ids.Count == 0) yield break;

        using var response = await SendAsync(client, HttpMethod.Get, "v1/voices?schemaVersion=2", null, null, ct);
        var catalogue = await ReadArrayAsync(response, ct);
        foreach (var (id, project) in projects)
            foreach (var row in catalogue.EnumerateArray())
                if (String(row, "id") is { Length: > 0 and <= 48 } voice && ValidSegment(voice) && ids.Add($"{id}/{voice}"))
                    yield return new()
                    {
                        Id = $"{id}/{voice}", Name = $"{project.Name} · {String(row, "name") ?? voice}",
                        Type = "speech", OwnedBy = Id, Tags = ["voice"], Description = String(row, "description")
                    };
    }

    // Both native IDs and the project/voice selectors published in ListModelsAsync are speech-only.
    public bool IsSpeechModel(string model) => model.Split('/') switch
    {
        [var project] => ValidSegment(project),
        [var project, var voice] => ValidSegment(project) && ValidSegment(voice),
        _ => false
    };
    public bool IsTranscriptionModel(string model) => false;

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.StreamFormat is not (null or "" or "audio"))
            throw new ProviderRequestException("LynxTTS returns a complete audio file.", 422);
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("Invalid LynxTTS project or voice selector.", 422);
        if (string.IsNullOrWhiteSpace(request.Input) || request.Input.EnumerateRunes().Count() > 25_000)
            throw new ProviderRequestException("LynxTTS requires nonempty text of at most 25,000 characters.", 422);

        var parts = request.Model.Split('/');
        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechFields, legacyMetadata: true);
        var headerKey = headers.FirstOrDefault(entry => entry.Key.Equals("Idempotency-Key", StringComparison.OrdinalIgnoreCase)).Value;
        var bodyKey = Option(options, "idempotencyKey");
        if (headerKey is not null && bodyKey is not null && headerKey != bodyKey)
            throw new ProviderRequestException("LynxTTS idempotency keys do not match.", 422);
        var idempotencyKey = bodyKey ?? headerKey ?? Guid.NewGuid().ToString("N");
        if (idempotencyKey.Length is < 20 or > 100 || !idempotencyKey.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new ProviderRequestException("LynxTTS idempotencyKey must contain 20–100 ASCII letters, digits, hyphens or underscores.", 422);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(JobTimeout);
        var token = deadline.Token;
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        try
        {
            var projects = await ProjectsAsync(client, key, token);
            if (!projects.TryGetValue(parts[0], out var project)) throw new ProviderRequestException("LynxTTS project not found.", 404);
            var settings = project.Settings;
            var voice = (parts.Length == 2 ? parts[1] : request.Voice ?? Option(options, "voiceId")) ?? String(settings, "voiceId") ?? "phanin";
            if (string.IsNullOrWhiteSpace(voice) || voice.EnumerateRunes().Count() > 48)
                throw new ProviderRequestException("LynxTTS requires a valid voiceId.", 422);

            var format = SpeechFormat(request.ResponseFormat ?? Option(options, "outputFormat") ?? String(settings, "outputFormat") ?? "mp3");
            if (options.TryGetValue("combined", out var combined) && combined.ValueKind != JsonValueKind.True)
                throw new ProviderRequestException("LynxTTS speech requires a single combined output file.", 422);
            var instruction = request.Instructions ?? Option(options, "customInstruction") ?? String(settings, "customInstruction") ?? "";
            if (instruction.EnumerateRunes().Count() > 300)
                throw new ProviderRequestException("LynxTTS customInstruction must be at most 300 characters.", 422);
            var speed = request.Speed ?? SpeedOption(options) ?? Number(Property(settings, "speed")) ?? 1;
            if (!double.IsFinite(speed) || speed is < 0.5 or > 2 || Math.Abs(speed * 100 - Math.Round(speed * 100)) > 1e-8)
                throw new ProviderRequestException("LynxTTS speed must be 0.50–2.00 in increments of 0.01.", 422);

            var paragraph = new Dictionary<string, object> { ["order"] = 0, ["text"] = request.Input, ["voiceId"] = voice,
                ["speed"] = Math.Round(speed, 2), ["customInstruction"] = instruction };
            if (options.TryGetValue("pauseAfterMs", out var pause) && pause.ValueKind != JsonValueKind.Null)
            {
                if (pause.ValueKind != JsonValueKind.Number || !pause.TryGetInt32(out var ms) || ms is < 100 or > 10_000)
                    throw new ProviderRequestException("LynxTTS pauseAfterMs must be 100–10,000 milliseconds.", 422);
                paragraph["pauseAfterMs"] = ms;
            }
            // Serialize once: every retry of an ambiguous submission uses the exact same bytes and key.
            var payload = JsonSerializer.SerializeToUtf8Bytes(new { idempotencyKey, paragraphs = new[] { paragraph }, outputFormat = format, combined = true }, Json);
            using var accepted = await SendAsync(client, HttpMethod.Post, $"v1/projects/{Uri.EscapeDataString(parts[0])}/generate", key, payload, token);
            if (accepted.StatusCode != HttpStatusCode.Accepted) throw new IOException("LynxTTS did not accept the speech request.");
            var admission = await NativeHttp.ReadAsync<JsonElement>(accepted, Json, token);
            var job = UpstreamSegment(admission, "jobId");
            FailureIfTerminal(admission);

            var complete = await PollAsync(client, key, job, token);
            var output = UpstreamSegment(complete, "id");
            using var download = await SendAsync(client, HttpMethod.Get, $"v1/outputs/{output}/download", key, null, token);
            var audio = await ReadAudioAsync(download, format, token);
            var requiredCredits = Credits(complete) ?? Credits(admission);
            var metering = new Dictionary<string, object?> { ["required_credits"] = requiredCredits,
                ["audio_seconds"] = Number(Property(complete, "duration")) };
            // The OpenAPI default for replayed is false. A replay returns the prior reservation, not a new charge.
            if (requiredCredits is { } consumed && Property(admission, "replayed").ValueKind is JsonValueKind.False or JsonValueKind.Undefined)
                metering["credits_consumed"] = consumed;
            var metadata = NativeMediaOptions.Metadata(Id, new { usage = metering });
            return new SpeechProviderResponse(audio, metadata);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new ProviderRequestException("Timed out waiting for LynxTTS audio.", 504);
        }
    }

    internal static object? UsageForTelemetry(Dictionary<string, JsonElement>? metadata)
    {
        var native = metadata?.GetValueOrDefault(Id) ?? default;
        var usage = Property(native, "usage");
        var seconds = Number(Property(usage, "audio_seconds"));
        var credits = NonnegativeInt(Property(usage, "credits_consumed"));
        return seconds is not null || credits is not null ? new { audio_seconds = seconds, credits_consumed = credits } : null;
    }

    private static async Task<JsonElement> PollAsync(HttpClient client, string key, string job, CancellationToken ct)
    {
        for (var poll = 0; poll < MaxPolls; poll++)
        {
            using var response = await SendAsync(client, HttpMethod.Get, $"v1/jobs/{job}", key, null, ct);
            var state = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
            if (String(state, "status") == "completed") return state;
            FailureIfTerminal(state);
            var hint = RetryDelay(response);
            if (hint > JobTimeout) break;
            await Task.Delay(hint > PollInterval ? hint.Value : PollInterval, ct);
        }
        throw new ProviderRequestException("Timed out waiting for LynxTTS audio.", 504);
    }

    private static void FailureIfTerminal(JsonElement job)
    {
        var status = String(job, "status");
        if (status is "queued" or "processing" or "completed") return;
        if (status is not ("failed" or "cancelled" or "unavailable")) throw new JsonException("Unknown LynxTTS job status.");
        var reason = String(job, "terminalReason") is ("cancelled" or "service_unavailable" or "queue_timeout" or "retry_limit_exceeded"
            or "generation_failed" or "retention_expired") and var terminal ? $" ({terminal})" : "";
        throw new ProviderRequestException($"LynxTTS generation {status}{reason}.", status switch { "cancelled" => 409, "unavailable" => 503, _ => 502 });
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string path, string? key, byte[]? body, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(method, path);
            if (key is not null) NativeHttp.Bearer(key)(request.Headers);
            if (body is not null)
            {
                request.Content = new ByteArrayContent(body);
                request.Content.Headers.ContentType = new("application/json");
            }
            HttpResponseMessage? response = null;
            using var perAttempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
            perAttempt.CancelAfter(TimeSpan.FromSeconds(45));
            try
            {
                response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, perAttempt.Token);
                // A broken acceptance body is an ambiguous submission too. Read it within the retry scope.
                if (body is not null && response.StatusCode == HttpStatusCode.Accepted)
                    await response.Content.LoadIntoBufferAsync(64 * 1024, perAttempt.Token);
            }
            catch (Exception ex) when (attempt + 1 < MaxAttempts && !ct.IsCancellationRequested
                && ex is HttpRequestException { StatusCode: null } or IOException or OperationCanceledException)
            {
                response?.Dispose();
                await Task.Delay(Backoff(attempt), ct);
                continue;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                response?.Dispose();
                throw new ProviderRequestException("LynxTTS did not respond in time.", 504);
            }
            catch { response?.Dispose(); throw; }
            var retry = RetryDelay(response) ?? Backoff(attempt);
            if (attempt + 1 < MaxAttempts && retry <= JobTimeout && (response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500))
            {
                response.Dispose();
                await Task.Delay(retry, ct);
                continue;
            }

            try
            {
                await NativeHttp.EnsureSuccessAsync(response, request, client.DefaultRequestHeaders, ct, ErrorMessage,
                    errorCode: body => String(Property(body, "error"), "code"));
                return response;
            }
            catch { response.Dispose(); throw; }
        }
    }

    private static TimeSpan Backoff(int attempt) => TimeSpan.FromSeconds((1 << attempt) + Random.Shared.NextDouble());
    private static TimeSpan? RetryDelay(HttpResponseMessage response)
    {
        var retry = response.Headers.RetryAfter;
        var delay = retry?.Delta ?? retry?.Date - DateTimeOffset.UtcNow;
        return delay is { } time && time >= TimeSpan.Zero ? time : null;
    }

    private static string ErrorMessage(JsonElement body)
    {
        var id = String(Property(body, "error"), "requestId");
        return id is { Length: > 0 and <= 100 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            ? $"LynxTTS rejected the request (request ID: {id})." : "LynxTTS rejected the request.";
    }

    private static async Task<ByteArrayContent> ReadAudioAsync(HttpResponseMessage response, string format, CancellationToken ct)
    {
        var mime = format == "wav" ? "audio/wav" : "audio/mpeg";
        if (response.Content.Headers.ContentType?.MediaType?.Equals(mime, StringComparison.OrdinalIgnoreCase) != true
            || response.Content.Headers.ContentLength is 0 or > AudioLimit) throw new IOException("LynxTTS did not return valid audio.");
        await using var source = await response.Content.ReadAsStreamAsync(ct);
        using var copy = new MemoryStream();
        var buffer = new byte[16384];
        while (await source.ReadAsync(buffer, ct) is > 0 and var length)
        {
            if (copy.Length + length > AudioLimit) throw new IOException("LynxTTS audio exceeds the inline size limit.");
            copy.Write(buffer, 0, length);
        }
        if (copy.Length == 0) throw new IOException("LynxTTS returned empty audio.");
        var audio = new ByteArrayContent(copy.GetBuffer(), 0, (int)copy.Length);
        audio.Headers.ContentType = new(mime);
        return audio;
    }

    private sealed record Project(string Name, JsonElement Settings);

    private static async Task<Dictionary<string, Project>> ProjectsAsync(HttpClient client, string key, CancellationToken ct)
    {
        using var response = await SendAsync(client, HttpMethod.Get, "v1/projects", key, null, ct);
        var projects = new Dictionary<string, Project>(StringComparer.Ordinal);
        foreach (var row in (await ReadArrayAsync(response, ct)).EnumerateArray())
            if (Property(row, "archived").ValueKind == JsonValueKind.False && String(row, "id") is { } id && ValidSegment(id))
                projects.TryAdd(id, new(String(row, "name") ?? id, Property(row, "settings")));
        return projects;
    }

    private static async Task<JsonElement> ReadArrayAsync(HttpResponseMessage response, CancellationToken ct)
        => await NativeHttp.ReadAsync<JsonElement>(response, Json, ct) is { ValueKind: JsonValueKind.Array } array
            ? array : throw new JsonException("Invalid LynxTTS catalogue.");

    private static string UpstreamSegment(JsonElement body, string field)
        => String(body, field) is { } id && ValidSegment(id) ? Uri.EscapeDataString(id) : throw new JsonException("Invalid LynxTTS job or output ID.");

    private static bool ValidSegment(string id)
        => id.Length is > 0 and <= 256 && id is not ("." or "..") && !id.Any(c => c is '/' or '\\' || char.IsControl(c));

    private static string? Option(Dictionary<string, JsonElement> options, string field)
        => options.TryGetValue(field, out var item) && item.ValueKind != JsonValueKind.Null
            ? item.ValueKind == JsonValueKind.String ? item.GetString() : throw new ProviderRequestException($"LynxTTS {field} must be a string.", 422) : null;

    private static double? SpeedOption(Dictionary<string, JsonElement> options)
        => options.TryGetValue("speed", out var speed) && speed.ValueKind != JsonValueKind.Null
            ? Number(speed) ?? throw new ProviderRequestException("LynxTTS speed must be numeric.", 422) : null;

    private static string SpeechFormat(string format) => format.ToLowerInvariant() switch
    {
        "mp3" or "audio/mpeg" or "audio/mp3" => "mp3",
        "wav" or "audio/wav" => "wav",
        _ => throw new ProviderRequestException("LynxTTS supports MP3 and WAV only.", 422)
    };

    private static double? Number(JsonElement value)
        => value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number) && number >= 0 ? number : null;
    private static int? NonnegativeInt(JsonElement value)
        => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && number >= 0 ? number : null;
    private static int? Credits(JsonElement row) => NonnegativeInt(Property(row, "requiredCredits"));
}
