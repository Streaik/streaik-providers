using System.Net.Http.Headers;
using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class CaseDevProvider
{
    private static readonly HashSet<string> TranscriptionFields = new(StringComparer.OrdinalIgnoreCase)
        { "model", "file", "audio", "audio_url", "vault_id", "object_id", "speech_models", "response_format", "stream", "language" };

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(model) || audio.CanSeek && audio.Length <= audio.Position)
            throw new ProviderRequestException("Case.dev transcription requires a model and an audio file.");
        if (!MediaTypeHeaderValue.TryParse(mediaType, out var type)) throw new ProviderRequestException("Invalid audio content type.");
        var filename = new string(Path.GetFileName(fileName).Where(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_').Take(120).ToArray()).Trim('.');
        if (filename.Length == 0) filename = "audio";
        var payload = NativeMediaOptions.Read(Id, options, TranscriptionFields);
        if (!string.IsNullOrWhiteSpace(language)) NativeMediaOptions.Set(payload, "language_code", language);
        var warnings = new List<object>();
        using var client = CreateClient();
        var key = ApiKey();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(30));
        var operationCt = deadline.Token;
        string? vault = null;
        try
        {
            var created = await PostAsync("vault", new { name = $"streaik-transcription-{Guid.NewGuid():N}",
                description = "Temporary Streaik transcription input.", enableGraph = false, enableIndexing = false });
            vault = Segment(String(created, "id"));
            var upload = await PostAsync($"vault/{vault}/upload", new { filename, contentType = mediaType, auto_index = false });
            var uploadUri = PublicMediaDelivery.RequirePublicHttpsUri(String(upload, "uploadUrl") ?? String(upload, "upload_url"));
            var objectId = String(upload, "objectId") ?? String(upload, "object_id");
            if (string.IsNullOrWhiteSpace(objectId)) throw new JsonException("Case.dev did not return an upload object ID.");

            // The presigned URL is a separate, public HTTPS destination. Do not copy Case.dev auth or ingress headers.
            using (var storage = CreateClient(StorageClient))
            using (var put = new HttpRequestMessage(HttpMethod.Put, uploadUri) { Content = new StreamContent(audio) })
            {
                put.Content.Headers.ContentType = type;
                using var uploaded = await storage.SendAsync(put, HttpCompletionOption.ResponseHeadersRead, operationCt);
                if (!uploaded.IsSuccessStatusCode) throw new IOException($"Case.dev transcription upload failed ({(int)uploaded.StatusCode}).");
            }

            NativeMediaOptions.Set(payload, "vault_id", String(created, "id"));
            NativeMediaOptions.Set(payload, "object_id", objectId);
            NativeMediaOptions.Set(payload, "speech_models", new[] { model });
            var started = await PostAsync("voice/transcription", payload);
            var job = Segment(String(started, "id"));
            JsonElement status;
            for (var delay = 1000; ; delay = Math.Min(delay * 3 / 2, 5000))
            {
                status = await NativeHttp.GetAsync<JsonElement>(client, $"voice/transcription/{job}", Bearer(key), operationCt);
                switch (String(status, "status")?.ToLowerInvariant())
                {
                    case "completed": break;
                    case "failed" or "error" or "canceled" or "cancelled": throw new IOException("Case.dev transcription failed.");
                    case null or "": throw new JsonException("Case.dev did not return a transcription status.");
                    default: await Task.Delay(delay, operationCt); continue;
                }
                break;
            }

            var result = status;
            if (String(status, "result_object_id") is { Length: > 0 } resultId)
            {
                using var download = await MediaHttp.SendAsync(client, HttpMethod.Get,
                    $"vault/{vault}/objects/{Segment(resultId)}/download", null, "Bearer", key, headers, operationCt);
                var raw = await download.Content.ReadAsStringAsync(operationCt);
                try
                {
                    using var document = JsonDocument.Parse(raw);
                    result = document.RootElement.ValueKind == JsonValueKind.String
                        ? JsonSerializer.SerializeToElement(new { text = document.RootElement.GetString() }) : document.RootElement.Clone();
                }
                catch (JsonException) { result = JsonSerializer.SerializeToElement(new { text = raw }); }
            }

            var segments = Array(Property(result, "utterances")).Where(item => !string.IsNullOrWhiteSpace(String(item, "text")))
                .Select(item => new TranscriptionSegment { Text = String(item, "speaker") is { Length: > 0 } speaker
                        ? $"{speaker}: {String(item, "text")}" : String(item, "text")!,
                    StartSecond = (Number(item, "start") ?? 0) / 1000, EndSecond = (Number(item, "end") ?? 0) / 1000 }).ToArray();
            return new TranscriptionResponse
            {
                Text = String(result, "text") ?? string.Join('\n', segments.Select(segment => segment.Text)),
                Language = String(result, "language_code") ?? String(status, "language_code"),
                DurationInSeconds = Number(result, "audio_duration") ?? Number(status, "audio_duration"),
                Segments = segments, Warnings = warnings, ProviderMetadata = NativeMediaOptions.Metadata(Id, new { transcriptionId = String(started, "id") }),
                Response = new() { ModelId = model, Timestamp = DateTime.UtcNow, Body = result },
            };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new IOException("Timed out waiting for Case.dev transcription.");
        }
        finally
        {
            if (vault is not null)
            {
                // Cleanup gets its own bounded lifetime, even when the original request was canceled.
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Delete, $"vault/{vault}?async=false");
                    Bearer(key)(request.Headers);
                    using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cleanup.Token);
                    if (!response.IsSuccessStatusCode && response.StatusCode != System.Net.HttpStatusCode.NotFound) Warn();
                }
                catch (Exception error) when (error is HttpRequestException or OperationCanceledException or IOException) { Warn(); }
            }
        }

        async Task<JsonElement> PostAsync<T>(string path, T body)
            => await JsonAsync<JsonElement>(client, HttpMethod.Post, path, Body(body), "Bearer", key, headers, operationCt);
        void Warn() => warnings.Add(new { type = "cleanup_failed", provider = Id, resource = "vault" });
    }

    private static string Segment(string? value)
        => !string.IsNullOrWhiteSpace(value) && value is not ("." or "..") ? Uri.EscapeDataString(value)
            : throw new JsonException("Case.dev returned an invalid resource ID.");

    private static double? Number(JsonElement item, string name)
        => Property(item, name) is { ValueKind: JsonValueKind.Number } number && number.TryGetDouble(out var value) && double.IsFinite(value) ? value : null;
}
