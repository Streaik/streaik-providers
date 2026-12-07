using System.Text.Json;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.WavenAI;

internal sealed partial class WavenAIProvider
{
    private static readonly IReadOnlyDictionary<string, string> EmptyHeaders = new Dictionary<string, string>();

    private static bool Flag(Dictionary<string, JsonElement> fields, string name, bool remove)
    {
        if (!fields.TryGetValue(name, out var value)) return false;
        if (remove) fields.Remove(name);
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new ProviderRequestException($"WavenAI {name} must be a boolean.")
        };
    }

    private static MultipartFormDataContent Multipart(Dictionary<string, JsonElement> fields)
    {
        var form = new MultipartFormDataContent();
        try
        {
            foreach (var (name, value) in fields)
            {
                if (name is "reference_audio" or "prompt_audio")
                {
                    var data = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                    var comma = data?.IndexOf(',') ?? -1;
                    if (data is null || comma is < 12 or > 96 || !data.StartsWith("data:audio/", StringComparison.OrdinalIgnoreCase)
                        || !data[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
                        throw new ProviderRequestException($"WavenAI {name} must be a base64 audio data URL.");
                    if (data.Length - comma - 1 > (AudioLimit + 2) / 3 * 4)
                        throw new ProviderRequestException("WavenAI reference audio exceeds the inline size limit.", 413);
                    byte[] bytes;
                    try { bytes = Convert.FromBase64String(data[(comma + 1)..]); }
                    catch (FormatException) { throw new ProviderRequestException($"Invalid base64 in WavenAI {name}."); }
                    if (bytes.Length == 0 || bytes.Length > AudioLimit) throw new ProviderRequestException("Invalid WavenAI reference audio size.");
                    var media = data[5..(comma - 7)];
                    var extension = media.ToLowerInvariant() switch
                    {
                        "audio/wav" or "audio/x-wav" => "wav", "audio/mpeg" => "mp3", "audio/ogg" => "ogg",
                        "audio/flac" => "flac", "audio/mp4" or "audio/x-m4a" => "m4a", _ => "bin"
                    };
                    AddFile(form, name, new MemoryStream(bytes, writable: false), media, $"audio.{extension}");
                }
                else form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);
            }
            return form;
        }
        catch { form.Dispose(); throw; }
    }

    private static IReadOnlyDictionary<string, string> NativeTransport(IReadOnlyDictionary<string, JsonElement>? options,
        IReadOnlyDictionary<string, string> headers)
    {
        var result = new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase);
        if (options is null) return result;
        var nestedHeaders = options.GetValueOrDefault("headers");
        if (options.TryGetValue(Id, out var scoped) && Property(scoped, "headers") is { ValueKind: not JsonValueKind.Undefined } nested)
            nestedHeaders = nested;
        if (nestedHeaders.ValueKind == JsonValueKind.Undefined) return result;
        if (nestedHeaders.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("WavenAI headers must be an object.");
        foreach (var field in nestedHeaders.EnumerateObject())
        {
            if (!NativeHeaders.Contains(field.Name, StringComparer.OrdinalIgnoreCase))
                throw new ProviderRequestException("Unsupported WavenAI transport header.");
            if (field.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.True or JsonValueKind.False))
                throw new ProviderRequestException("Invalid WavenAI transport header value.");
            var value = field.Value.ValueKind == JsonValueKind.String ? field.Value.GetString()! : field.Value.GetRawText();
            if (value.Length > 512 || value.Any(char.IsControl)) throw new ProviderRequestException("Invalid WavenAI transport header value.");
            result.TryAdd(field.Name, value);
        }
        return result;
    }

    private static Task<JsonElement> SendJsonAsync(HttpClient client, HttpMethod method, string path, HttpContent? content,
        IReadOnlyDictionary<string, string> headers, string key, CancellationToken ct)
        => JsonAsync<JsonElement>(client, method, path, content, "Bearer", key, headers, ct);

    private static async Task<JsonElement> WaitAsync(HttpClient client, string path, JsonElement job, string key, CancellationToken ct)
    {
        var id = String(job, "job_id");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(30));
        try
        {
            while (true)
            {
                var state = String(job, "status");
                if (state == "completed") return job;
                if (state is "failed" or "cancelled" or "dead_letter") throw new IOException($"WavenAI job {state}.");
                if (state is not ("pending" or "processing" or "retrying") || id is null or "" or "." or ".." || id.Length > 256
                    || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
                    throw new JsonException("WavenAI returned an invalid job status or ID.");
                await Task.Delay(TimeSpan.FromSeconds(1), deadline.Token);
                job = await SendJsonAsync(client, HttpMethod.Get, $"{path}/{id}", null, EmptyHeaders, key, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        { throw new ProviderRequestException("WavenAI job timed out.", 504); }
    }

    private static async Task<HttpContent> ReadAudioAsync(HttpResponseMessage response, string format, CancellationToken ct)
    {
        var type = response.Content.Headers.ContentType?.MediaType;
        if (type is null or "application/octet-stream") type = format switch
        {
            "wav" => "audio/wav", "ogg" or "opus" => "audio/ogg", "flac" => "audio/flac",
            "aac" => "audio/aac", "pcm" => "audio/pcm", _ => "audio/mpeg"
        };
        if (!type.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)) throw new JsonException("WavenAI did not return audio.");
        await response.Content.LoadIntoBufferAsync(AudioLimit, ct);
        var audio = await response.Content.ReadAsByteArrayAsync(ct);
        if (audio.Length == 0) throw new JsonException("WavenAI returned empty speech audio.");
        return new ByteArrayContent(audio) { Headers = { ContentType = new(type) } };
    }
}
