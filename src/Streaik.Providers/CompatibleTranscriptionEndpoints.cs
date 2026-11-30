using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed class CompatibleTranscriptionEndpoints(IHttpClientFactory clients, IProviderCredentials credentials, string id)
{
    private const string Path = "v1/audio/transcriptions";
    private const int MaxAudioBytes = 25 * 1024 * 1024;
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase) { "model", "file", "stream" };

    public async Task<HttpResponseMessage> NativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var options = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, values) in request)
        {
            if (Controls.Contains(name)) continue;
            if (name == id || name == "providerOptions")
            {
                try { options[name] = JsonSerializer.Deserialize<JsonElement>(values.ToString()); }
                catch (JsonException) { throw new ProviderRequestException($"'{name}' must be valid JSON."); }
            }
            else if (values.Count > 1) options[name] = JsonSerializer.SerializeToElement(values.ToArray());
            else options[name] = JsonSerializer.SerializeToElement(values.ToString());
        }

        var file = request.Files.GetFile("file") ?? throw new ProviderRequestException("'file' is required.");
        using var form = Form(model, NativeMediaOptions.Read(id, options, Controls), stream: request["stream"] == "true");
        AddFile(form, "file", file);
        return await SendAsync(form, headers, ct);
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = NativeMediaOptions.Read(id, options, Controls);
        if (!string.IsNullOrWhiteSpace(language)) fields["language"] = JsonSerializer.SerializeToElement(language);
        using var form = Form(model, fields, stream: false, defaultFormat: "verbose_json");
        AddFile(form, "file", audio, mediaType, fileName);
        using var response = await SendAsync(form, headers, ct);
        var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        return new() { Text = String(body, "text") ?? throw new JsonException("Missing transcription text."),
            Language = String(body, "language"), DurationInSeconds = Number(body, "duration"),
            Segments = Array(Property(body, "segments")).Select(part => new TranscriptionSegment { Text = String(part, "text") ?? "",
                StartSecond = Number(part, "start") ?? 0, EndSecond = Number(part, "end") ?? 0 }).ToArray(),
            ProviderMetadata = NativeMediaOptions.Metadata(id, body) };
    }

    public async IAsyncEnumerable<StreamingTranscriptionPart> StreamAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var (ext, mime) = request.InputAudioFormat.Type switch
        {
            "wav" or "audio/wav" => ("wav", "audio/wav"), "mp3" or "audio/mpeg" => ("mp3", "audio/mpeg"),
            "webm" or "audio/webm" => ("webm", "audio/webm"), "flac" or "audio/flac" => ("flac", "audio/flac"),
            "mp4" or "m4a" or "audio/mp4" => ("m4a", "audio/mp4"), "ogg" or "audio/ogg" => ("ogg", "audio/ogg"),
            _ => throw new ProviderRequestException("Unsupported transcription audio format.", 415)
        };
        if (request.Audio.Length > ((MaxAudioBytes + 2) / 3) * 4)
            throw new ProviderRequestException("Audio exceeds the transcription size limit.", 413);
        byte[] bytes;
        try { bytes = Convert.FromBase64String(request.Audio); }
        catch (FormatException) { throw new ProviderRequestException("Invalid base64 audio."); }
        if (bytes.Length is 0 or > MaxAudioBytes) throw new ProviderRequestException("Invalid audio length.", 413);

        using var form = Form(request.Model, NativeMediaOptions.ReadScoped(id, request.ProviderOptions, Controls), stream: true);
        AddFile(form, "file", new MemoryStream(bytes, writable: false), mime, $"audio.{ext}");
        using var response = await SendAsync(form, headers, ct);
        yield return new TranscriptionStreamStartPart();
        yield return new TranscriptionResponseMetadataPart { Timestamp = DateTime.UtcNow, ModelId = request.Model };
        await foreach (var part in NativeHttp.ReadSseAsync<JsonElement>(response, Json, part => String(part, "type") is "transcript.text.done" or "error", ct))
        {
            if (request.IncludeRawChunks == true) yield return new TranscriptionRawPart { RawValue = part };
            switch (String(part, "type"))
            {
                case "transcript.text.delta": yield return new TranscriptionDeltaPart { Delta = String(part, "delta") ?? "" }; break;
                case "transcript.text.done":
                    yield return new TranscriptionFinishPart { Text = String(part, "text") ?? throw new JsonException("Missing transcription text.") };
                    yield break;
                case "error": throw new IOException("Provider transcription stream failed.");
            }
        }
        throw new IOException("Provider transcription stream ended without completion.");
    }

    private async Task<HttpResponseMessage> SendAsync(MultipartFormDataContent form, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = clients.CreateClient(id);
        return await MediaHttp.SendAsync(client, HttpMethod.Post, Path, form, "Bearer", RequiredKey(credentials, id), headers, ct);
    }

    private static MultipartFormDataContent Form(string model, Dictionary<string, JsonElement> fields, bool stream, string? defaultFormat = null)
    {
        var form = new MultipartFormDataContent();
        try
        {
            form.Add(new StringContent(model), "model");
            if (stream) form.Add(new StringContent("true"), "stream");
            if (fields.Remove("responseFormat", out var format)) fields.TryAdd("response_format", format);
            if (fields.Remove("timestampGranularities", out var granularities)) fields.TryAdd("timestamp_granularities", granularities);
            if (defaultFormat is not null && (fields.ContainsKey("timestamp_granularities") || fields.ContainsKey("timestamp_granularities[]")))
                fields["response_format"] = JsonSerializer.SerializeToElement("verbose_json");
            if (defaultFormat is not null) fields.TryAdd("response_format", JsonSerializer.SerializeToElement(defaultFormat));
            foreach (var (name, value) in fields)
            {
                if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) continue;
                if (value.ValueKind == JsonValueKind.Array && name is "timestamp_granularities" or "timestamp_granularities[]")
                    foreach (var item in value.EnumerateArray()) Add(name, item);
                else Add(name, value);
            }
            return form;
        }
        catch { form.Dispose(); throw; }

        void Add(string name, JsonElement value) => form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);
    }

    private static double? Number(JsonElement body, string name)
        => Property(body, name) is { ValueKind: JsonValueKind.Number } n ? n.GetDouble() : null;
}
