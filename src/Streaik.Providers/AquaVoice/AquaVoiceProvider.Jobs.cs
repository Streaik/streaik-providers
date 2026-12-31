using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class AquaVoiceProvider
{
    private const string Jobs = "audio/transcription-jobs";

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var file = request.Files.GetFile("file") ?? throw new ProviderRequestException("An audio file is required.", 400);
        await using var audio = file.OpenReadStream();
        var values = request.SelectMany(p => p.Value.Select(v => new KeyValuePair<string, string>(p.Key, v ?? "")));
        return await UploadAsync(model, audio, file.ContentType, file.FileName, values, headers, ct);
    }

    private async Task<HttpResponseMessage> UploadAsync(string model, Stream audio, string mediaType, string fileName,
        IEnumerable<KeyValuePair<string, string>> fields, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (model != Avalon) throw new ProviderRequestException("Choose Avalon 2 for batch transcription.", 400);
        using var form = new MultipartFormDataContent();
        AddFile(form, "file", audio, mediaType, fileName);
        form.Add(new StringContent(Avalon), "model");
        var job = false;
        foreach (var (name, value) in fields)
        {
            if (name == "job")
            {
                if (!bool.TryParse(value, out job)) throw new ProviderRequestException("job must be a boolean.", 400);
                continue;
            }
            if (name == "stream" && !string.Equals(value, "false", StringComparison.OrdinalIgnoreCase))
                throw new ProviderRequestException("Avalon 2 is batch-only.", 400);
            if (name is "language" or "prompt" or "response_format" or "diarize" or "max_speakers" or "temperature" or "stream"
                or "timestamp_granularities" or "timestamp_granularities[]") form.Add(new StringContent(value), name);
        }
        using var client = clients.CreateClient(Id);
        client.Timeout = TimeSpan.FromSeconds(240);
        client.DefaultRequestHeaders.Authorization = new("Bearer", RequiredKey(credentials, Id));
        using var post = new HttpRequestMessage(HttpMethod.Post, job ? Jobs : "audio/transcriptions") { Content = form };
        post.Headers.Add("Idempotency-Key", headers.GetValueOrDefault("Idempotency-Key") ?? Guid.NewGuid().ToString("N"));
        if (headers.TryGetValue("X-Client-Request-Id", out var correlation)) post.Headers.Add("X-Client-Request-Id", correlation);
        var response = await client.SendAsync(post, ct);
        var recover = !job && response.StatusCode == HttpStatusCode.GatewayTimeout;
        if (!recover && (!job || !response.IsSuccessStatusCode)) return response;
        string? id;
        try
        {
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            id = String(recover ? Property(body, "error") : body, recover ? "job_id" : "id");
            if (recover && string.IsNullOrEmpty(id)) return response;
        }
        catch (JsonException) when (recover) { return response; }
        catch { response.Dispose(); throw; }
        response.Dispose();
        if (string.IsNullOrWhiteSpace(id) || id is "." or ".." || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')))
            throw new JsonException("Invalid Aqua Voice job ID.");
        // Never follow an upstream result_url with the provider credential.
        var path = Jobs + "/" + Uri.EscapeDataString(id);
        var result = false;
        for (var attempt = 0; attempt < 1800; attempt++)
        {
            var poll = await client.GetAsync(result ? path + "/result" : path, ct);
            if (result && poll.IsSuccessStatusCode) return poll;
            if (!poll.IsSuccessStatusCode && (!poll.Headers.TryGetValues("x-should-retry", out var retry) || !retry.Contains("true"))) return poll;
            using (poll)
            {
                if (poll.IsSuccessStatusCode)
                {
                    var state = await NativeHttp.ReadAsync<JsonElement>(poll, Json, ct);
                    if (String(state, "id") != id) throw new JsonException("Mismatched Aqua Voice job.");
                    switch (String(state, "status"))
                    {
                        case "succeeded": result = true; continue;
                        case "queued": break;
                        case "failed": case "abandoned": throw new ProviderRequestException("Aqua Voice transcription job failed or was abandoned.", 502);
                        default: throw new JsonException("Unknown Aqua Voice job state.");
                    }
                }
                var after = poll.Headers.RetryAfter;
                var delay = after?.Delta ?? after?.Date - DateTimeOffset.UtcNow ?? TimeSpan.FromSeconds(2);
                if (delay > TimeSpan.Zero) await Task.Delay(delay, ct);
            }
        }
        throw new ProviderRequestException("Aqua Voice transcription job timed out.", 504);
    }
}
