using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class VoicesAzRegistration
{
    public static IServiceCollection AddVoicesAz(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, VoicesAzProvider.Id, "https://voices.az/api/");
        PublicMediaDelivery.AddClient(services, VoicesAzProvider.Assets);
        return services.AddProvider<VoicesAzProvider>(VoicesAzProvider.Id, "Idempotency-Key");
    }
}

internal sealed class VoicesAzProvider(IHttpClientFactory clients, IProviderCredentials credentials, TimeProvider? time = null)
    : IModelListingProvider, ISpeechProvider, ITranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "voicesaz", Assets = "voicesaz-assets";
    private const string Tts = "text-to-speech", Stt = "speech-to-text";
    private readonly TimeProvider clock = time ?? TimeProvider.System;
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "file", "audio", "voice", "text", "input", "export", "youtube_url", "stream", "response_format" };

    public bool IsSpeechModel(string model) => model == Tts || model.StartsWith(Tts + "/", StringComparison.Ordinal)
        && PositiveId(model[(Tts.Length + 1)..]) is not null;
    public bool IsTranscriptionModel(string model) => model == Stt;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var key = credentials.GetApiKey(Id);
        if (string.IsNullOrWhiteSpace(key)) yield break;
        yield return new() { Id = Stt, Type = "transcription", Name = "Speech to text", OwnedBy = "Voices.az" };
        yield return new() { Id = Tts, Type = "speech", Name = "Text to speech", OwnedBy = "Voices.az" };

        // Pages include private voices and temporary availability; never cache across accounts.
        using var client = clients.CreateClient(Id);
        var seen = new HashSet<int>();
        for (var page = 1; page <= 100; page++)
        {
            if (page > 1) await Task.Delay(TimeSpan.FromSeconds(1), clock, ct);
            var data = await SendAsync(client, $"get-voices/{page}", key, ct);
            var meta = Property(data, "meta");
            if (ReadId(meta, "current_page") != page) throw new JsonException("Unexpected Voices.az page.");
            if (Property(data, "voices") is not { ValueKind: JsonValueKind.Array } voices) throw new JsonException("Missing Voices.az voices.");
            foreach (var voice in voices.EnumerateArray())
            {
                if (Property(voice, "available").ValueKind == JsonValueKind.False || PositiveId(Property(voice, "id").ToString()) is not { } id
                    || !seen.Add(id)) continue;
                var languages = Array(Property(voice, "languages")).Select(x => String(x, "code")).OfType<string>();
                yield return new() { Id = $"{Tts}/{id}", Type = "speech", OwnedBy = "Voices.az", Tags = ["voice"],
                    Name = String(voice, "full_name") ?? id.ToString(CultureInfo.InvariantCulture),
                    Description = string.Join(" · ", new[] { String(voice, "tier"), string.Join(", ", languages) }.Where(x => !string.IsNullOrEmpty(x))) };
            }
            if (page >= ReadId(meta, "last_page")) yield break;
        }
        throw new JsonException("Voices.az exceeded the voice discovery page limit.");
    }

    private static int? PositiveId(string? value)
        => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : null;

    private static int ReadId(JsonElement data, string name) => PositiveId(Property(data, name).ToString())
        ?? throw new JsonException($"Missing Voices.az {name}.");

    private static async Task<int?> LanguageAsync(HttpClient client, string key, string service, string? language,
        Dictionary<string, JsonElement> fields, CancellationToken ct)
    {
        if (fields.TryGetValue("language_id", out var id)) return PositiveId(id.ToString())
            ?? throw new ProviderRequestException("Voices.az requires a positive language_id.");
        language = string.IsNullOrWhiteSpace(language) ? NativeMediaOptions.StringOption(fields, "language") : language;
        if (string.IsNullOrWhiteSpace(language)) return null;
        var data = await SendAsync(client, $"languages?service={service}", key, ct);
        var code = language.Split('-', '_')[0];
        foreach (var row in Array(Property(data, "languages")))
            if (string.Equals(String(row, "code"), code, StringComparison.OrdinalIgnoreCase)) return ReadId(row, "id");
        throw new ProviderRequestException($"Unsupported Voices.az {service} language.", 422);
    }

    private static async Task<JsonElement> SendAsync(HttpClient client, string path, string key, CancellationToken ct,
        HttpContent? content = null, IReadOnlyDictionary<string, string>? headers = null)
    {
        using var request = new HttpRequestMessage(content is null ? HttpMethod.Get : HttpMethod.Post, path) { Content = content };
        request.Headers.Add("X-API-KEY", key);
        if (content is not null)
        {
            var token = headers?.FirstOrDefault(h => h.Key.Equals("Idempotency-Key", StringComparison.OrdinalIgnoreCase)).Value
                ?? Guid.NewGuid().ToString("N");
            if (token.Length is < 1 or > 64 || token.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or ':' or '-')))
                throw new ProviderRequestException("Invalid Voices.az Idempotency-Key.");
            request.Headers.Add("Idempotency-Key", token);
        }
        static string? Error(JsonElement body) => String(Property(body, "error"), "message") ?? String(body, "message");
        static string? Code(JsonElement body) => String(Property(body, "error"), "type") ?? String(Property(body, "data"), "reason");
        using var response = await NativeHttp.SendAsync(client, request, ct, Error, Code);
        var root = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        if (Property(root, "success").ValueKind != JsonValueKind.True || Property(root, "data").ValueKind != JsonValueKind.Object)
            throw new UpstreamHttpException(HttpStatusCode.BadGateway, ProviderErrorText.Sanitize(Error(root), [key]) ?? "Invalid Voices.az response.");
        return Property(root, "data");
    }

    private async Task<JsonElement> PollAsync(HttpClient client, string path, string key, Func<JsonElement, bool> finished, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        var start = clock.GetTimestamp();
        var backoff = 0;
        try
        {
            for (var attempt = 0; attempt < 150; attempt++)
            {
                var interval = clock.GetElapsedTime(start).TotalSeconds <= 14 ? 1 : 2;
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(interval, backoff)), clock, timeout.Token);
                backoff = 0;
                try
                {
                    var data = await SendAsync(client, path, key, timeout.Token);
                    if (finished(data)) return data;
                }
                catch (UpstreamHttpException error) when (error.StatusCode == HttpStatusCode.TooManyRequests
                    && PositiveId(error.RetryAfter) is >= 1 and <= 300)
                {
                    backoff = int.Parse(error.RetryAfter!, CultureInfo.InvariantCulture);
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested) { }
        throw new UpstreamHttpException(HttpStatusCode.GatewayTimeout, "Voices.az processing timed out.");
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model) || string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("Expected a Voices.az speech model and text.");
        if (request.StreamFormat is not (null or "audio") || request.ResponseFormat is not (null or "mp3" or "audio/mpeg"))
            throw new ProviderRequestException("Voices.az returns completed MP3 files only.", 422);
        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, Controls, legacyMetadata: true);
        var payload = new Dictionary<string, JsonElement> { ["text"] = JsonSerializer.SerializeToElement(request.Input), ["export"] = JsonSerializer.SerializeToElement(true) };
        foreach (var name in new[] { "speed", "emotion", "emotion_strength" })
            if (options.TryGetValue(name, out var value)) payload[name] = value;
        if (request.Speed is { } speed) NativeMediaOptions.Set(payload, "speed", speed);
        var voice = request.Model == Tts ? request.Voice ?? options.GetValueOrDefault("voice_id").ToString() : request.Model[(Tts.Length + 1)..];
        if (!string.IsNullOrEmpty(voice)) NativeMediaOptions.Set(payload, "voice_id", PositiveId(voice)
            ?? throw new ProviderRequestException("Expected a numeric Voices.az voice ID."));
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        if (await LanguageAsync(client, key, Tts, null, options, ct) is { } language) NativeMediaOptions.Set(payload, "language_id", language);
        var queued = await SendAsync(client, $"services/{Tts}/synthesize", key, ct, JsonContent.Create(payload), headers);
        var project = ReadId(queued, "project");
        var runId = String(queued, "request_id");
        if (string.IsNullOrWhiteSpace(runId) || !runId.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
            throw new JsonException("Invalid Voices.az request_id.");
        var run = await PollAsync(client, $"services/{Tts}/get-response/{Uri.EscapeDataString(runId)}", key, data => String(data, "status") switch
        {
            "IN_PROGRESS" => false, "COMPLETED" => true,
            "FAILED" => throw new UpstreamHttpException(HttpStatusCode.BadGateway, "Voices.az synthesis failed."),
            _ => throw new JsonException("Invalid Voices.az synthesis status.")
        }, ct);
        if (String(run, "export_error") is not null || String(run, "file") is not { Length: > 0 } file
            || Property(run, "outdated").ValueKind == JsonValueKind.True || file == String(run, "preview_url"))
            throw new UpstreamHttpException(HttpStatusCode.BadGateway, ProviderErrorText.Sanitize(String(run, "export_error"), [key]) ?? "Voices.az returned no current export.");
        if (file.Contains(key, StringComparison.Ordinal)) throw new JsonException("Invalid Voices.az download URL.");
        using var assets = clients.CreateClient(Assets);
        var (bytes, mime) = await PublicMediaDelivery.DownloadBytesAsync(assets, file, "audio/mpeg", 100 * 1024 * 1024, ct);
        if (bytes.Count == 0 || mime is not ("audio/mpeg" or "audio/mp3")) throw new JsonException("Missing Voices.az MP3.");
        var metadata = ToObject(run);
        metadata["request_id"] = runId;
        metadata["project"] = project;
        // A tariff or a free export's project quote is not a debit. A failed price lookup must not lose paid audio.
        if (Property(run, "free").ValueKind == JsonValueKind.False)
        {
            try
            {
                var detail = Property(await SendAsync(client, $"services/{Tts}/{project}", key, ct), "project");
                if (ReadId(detail, "id") == project && Property(detail, "is_paid").ValueKind == JsonValueKind.True
                    && Property(detail, "price") is { ValueKind: JsonValueKind.Object } price) metadata["price"] = Copy(price);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or IOException or OperationCanceledException) { }
        }
        var safe = NativeMediaOptions.SafeResult(JsonSerializer.SerializeToElement(metadata), key, file);
        var content = new ByteArrayContent(bytes.Array!, bytes.Offset, bytes.Count);
        content.Headers.ContentType = new("audio/mpeg");
        return new SpeechProviderResponse(content, NativeMediaOptions.Metadata(Id, safe))
        {
            ResponseBody = safe,
            Usage = Property(run, "duration") is { ValueKind: JsonValueKind.Number } duration
                ? JsonSerializer.SerializeToElement(new { duration }) : null
        };
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Unknown Voices.az transcription model.");
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var fields = NativeMediaOptions.Read(Id, options, Controls, legacyMetadata: true);
        var languageId = await LanguageAsync(client, key, Stt, language, fields, ct)
            ?? throw new ProviderRequestException("Voices.az recognition requires language or language_id.");
        using var form = new MultipartFormDataContent();
        AddFile(form, "voice", audio, mediaType, fileName);
        form.Add(new StringContent(languageId.ToString(CultureInfo.InvariantCulture)), "language_id");
        foreach (var name in new[] { "diarize", "remove_background", "convert_numbers" })
            if (fields.TryGetValue(name, out var value)) form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);
        var queued = await SendAsync(client, $"services/{Stt}/recognize", key, ct, form, headers);
        var id = ReadId(queued, "project_id");
        var final = await PollAsync(client, $"services/{Stt}/{id}", key, data =>
        {
            var project = Property(data, "project");
            if (ReadId(project, "id") != id) throw new JsonException("Voices.az project mismatch.");
            var status = ReadId(Property(project, "status"), "id");
            var body = Property(project, "body");
            if (Property(project, "is_expired").ValueKind == JsonValueKind.True) throw new UpstreamHttpException(HttpStatusCode.Gone, "Voices.az project expired.");
            if (Property(body, "unpaid").ValueKind == JsonValueKind.True) throw new UpstreamHttpException(HttpStatusCode.PaymentRequired, "Voices.az recognition unpaid.");
            if (status == 5) throw new UpstreamHttpException(HttpStatusCode.BadGateway, "Voices.az recognition rejected.");
            return status is 3 or 4 && Property(body, "percentage") is { ValueKind: JsonValueKind.Number } percentage && percentage.GetDouble() == 100;
        }, ct);
        var metadataFields = ToObject(final);
        metadataFields["queued"] = Copy(queued);
        var safe = NativeMediaOptions.SafeResult(JsonSerializer.SerializeToElement(metadataFields), key);
        var result = safe.GetProperty("project");
        var transcript = result.GetProperty("body");
        var silent = Property(transcript, "no_speech").ValueKind == JsonValueKind.True;
        var segments = silent ? System.Array.Empty<TranscriptionSegment>() : Array(Property(transcript, "blocks")).Select(block => new TranscriptionSegment
        {
            Text = String(block, "text") ?? throw new JsonException("Missing Voices.az block text."),
            StartSecond = Seconds(block, "start") ?? throw new JsonException("Missing Voices.az block start."),
            EndSecond = Seconds(block, "end") ?? throw new JsonException("Missing Voices.az block end.")
        }).ToArray();
        if (!silent && (segments.Length == 0 || segments.Any(s => s.StartSecond > s.EndSecond))) throw new JsonException("Invalid Voices.az transcript.");
        var text = string.Join(" ", segments.Select(segment => segment.Text));
        var metadata = NativeMediaOptions.Metadata(Id, safe);
        var duration = Seconds(result, "duration") ?? Seconds(queued, "duration");
        var usage = new Dictionary<string, JsonElement>();
        if (duration is not null) NativeMediaOptions.Set(usage, "duration", duration);
        if (Property(final, "words_count") is { ValueKind: JsonValueKind.Number } words) usage["words_count"] = words;
        return new() { Text = text, Language = String(Property(result, "language"), "code"), Segments = segments,
            DurationInSeconds = duration, Usage = usage.Count == 0 ? null : JsonSerializer.SerializeToElement(usage),
            ProviderMetadata = metadata, Response = new() { Timestamp = DateTime.UtcNow,
                Body = JsonSerializer.SerializeToElement(new { text }) } };
    }

    private static double? Seconds(JsonElement data, string name) => Property(data, name) is { ValueKind: JsonValueKind.Number } n
        && n.TryGetDouble(out var value) && double.IsFinite(value) && value >= 0 ? value : null;
}
