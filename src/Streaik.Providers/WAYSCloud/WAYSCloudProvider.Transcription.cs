using System.Net.Http.Headers;
using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.WAYSCloud;

internal sealed partial class WAYSCloudProvider
{
    private const int AudioLimit = 25 * 1024 * 1024;
    private static readonly HashSet<string> TranscriptionControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "file", "audio", "stream", "response_format", "content_type", "file_size_bytes" };

    public bool IsSpeechModel(string model) => false;
    public bool IsTranscriptionModel(string model) => model == TranscriptionModel;

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Select the WAYSCloud transcription model.", 422);
        if (!MediaTypeHeaderValue.TryParse(mediaType, out var mime) || mime.MediaType is not { } type
            || !type.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) && type != "video/mp4")
            throw new ProviderRequestException("WAYSCloud requires an audio file.", 415);
        if (audio.CanSeek && audio.Length - audio.Position > AudioLimit) throw new ProviderRequestException("WAYSCloud audio exceeds the size limit.", 413);
        using var buffer = new MemoryStream();
        var chunk = new byte[65536];
        while (await audio.ReadAsync(chunk, ct) is var received && received != 0)
        {
            if (buffer.Length + received > AudioLimit) throw new ProviderRequestException("WAYSCloud audio exceeds the size limit.", 413);
            buffer.Write(chunk, 0, received);
        }
        if (buffer.Length == 0) throw new ProviderRequestException("WAYSCloud requires a nonempty audio file.");

        var payload = NativeMediaOptions.Read(Id, options, TranscriptionControls);
        var nativeFileName = StringValue(payload, "filename") ?? (string.IsNullOrWhiteSpace(fileName) ? "audio" : fileName);
        if (string.IsNullOrWhiteSpace(nativeFileName) || nativeFileName.Length > 512 || nativeFileName.Any(char.IsControl))
            throw new ProviderRequestException("Invalid WAYSCloud filename.");
        NativeMediaOptions.Set(payload, "filename", nativeFileName);
        NativeMediaOptions.Set(payload, "language", string.IsNullOrWhiteSpace(language) ? StringValue(payload, "language") ?? "auto" : language);
        NativeMediaOptions.Set(payload, "content_type", mediaType);
        NativeMediaOptions.Set(payload, "file_size_bytes", buffer.Length);

        var started = DateTime.UtcNow;
        var key = ApiKey();
        using var client = CreateClient();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        var token = deadline.Token;
        string? jobPath = null;
        var warnings = new List<object>();
        try
        {
            var job = await NativeHttp.PostAsync<object, JsonElement>(client, "transcript/jobs", payload, NativeHttp.Bearer(key), headers, Json, token);
            if (String(job, "job_id") is not { } jobId || !ValidReference(jobId) || jobId.Contains('/') || jobId.Contains('\\'))
                throw new JsonException("WAYSCloud did not return a valid transcription job ID.");
            jobPath = "transcript/jobs/" + Uri.EscapeDataString(jobId);
            var uploadUrl = String(job, "upload_url");
            using (var transfer = CreateClient(UploadClient))
            using (var upload = new HttpRequestMessage(HttpMethod.Put, PublicMediaDelivery.RequirePublicHttpsUri(uploadUrl))
                   { Content = new ByteArrayContent(buffer.GetBuffer(), 0, (int)buffer.Length) })
            {
                upload.Content.Headers.ContentType = mime;
                using var result = await transfer.SendAsync(upload, HttpCompletionOption.ResponseHeadersRead, token);
                if (!result.IsSuccessStatusCode) throw new IOException("WAYSCloud transcription upload failed.");
            }

            using (var confirmed = await SendAsync(HttpMethod.Post, jobPath + "/upload-complete", token)) { }
            var delay = TimeSpan.FromSeconds(1);
            while (true)
            {
                using var polled = await SendAsync(HttpMethod.Get, jobPath, token);
                var raw = await NativeHttp.ReadAsync<JsonElement>(polled, Json, token);
                if (String(raw, "job_id") is { } returnedId && returnedId != jobId)
                    throw new JsonException("WAYSCloud returned a different transcription job.");
                var status = String(raw, "status")?.ToLowerInvariant() ?? throw new JsonException("Missing WAYSCloud transcription status.");
                if (status == "ready")
                {
                    var safe = NativeMediaOptions.SafeMediaResult(raw, key, [uploadUrl!, String(raw, "upload_url") ?? ""]);
                    var segments = Array(Property(raw, "segments")).Select(segment => new TranscriptionSegment
                    {
                        Text = String(segment, "text") ?? String(segment, "content") ?? "",
                        StartSecond = Number(segment, "start") ?? Number(segment, "start_sec") ?? Number(segment, "start_second") ?? 0,
                        EndSecond = Number(segment, "end") ?? Number(segment, "end_sec") ?? Number(segment, "end_second") ?? 0
                    }).Where(segment => !string.IsNullOrWhiteSpace(segment.Text)).ToArray();
                    return new() { Text = String(raw, "text") ?? string.Join(' ', segments.Select(segment => segment.Text)),
                        Language = String(raw, "language"), DurationInSeconds = Number(raw, "audio_duration_sec"), Segments = segments,
                        Warnings = warnings, ProviderMetadata = NativeMediaOptions.Metadata(Id, safe),
                        Response = new() { Timestamp = started, ModelId = model, Body = safe, Headers = NativeHttp.SafeResponseMetadataHeaders(polled) } };
                }
                if (status is "failed" or "expired" or "cancelled" or "canceled")
                    throw new IOException(ProviderErrorText.Sanitize(String(raw, "error_message"), [key, uploadUrl!]) ?? $"WAYSCloud transcription {status}.");
                await Task.Delay(delay, token);
                delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 1.5, 5));
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        { throw new ProviderRequestException("WAYSCloud transcription timed out.", 504); }
        finally
        {
            if (jobPath is not null)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { using var deleted = await SendAsync(HttpMethod.Delete, jobPath, cleanup.Token); }
                catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
                { warnings.Add(new { type = "cleanup_failed", provider = Id }); }
            }
        }

        async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, CancellationToken cancellationToken)
        {
            using var message = new HttpRequestMessage(method, path);
            NativeHttp.Bearer(key)(message.Headers);
            NativeHttp.ApplyHeaders(message, headers);
            return await NativeHttp.SendAsync(client, message, cancellationToken);
        }
    }

    private static string? StringValue(Dictionary<string, JsonElement> fields, string name)
        => fields.GetValueOrDefault(name) switch
        {
            { ValueKind: JsonValueKind.String } value => value.GetString(),
            { ValueKind: JsonValueKind.Undefined or JsonValueKind.Null } => null,
            _ => throw new ProviderRequestException($"WAYSCloud {name} must be a string.")
        };
    private static double? Number(JsonElement source, string name)
        => Property(source, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out var number) && double.IsFinite(number) ? number : null;
}
