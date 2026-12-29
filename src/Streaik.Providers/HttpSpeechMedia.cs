using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal static class HttpSpeechMedia
{
    internal static JsonObject SpeechPayload(string provider, AudioSpeechRequest request)
    {
        var fields = NativeMediaOptions.Read(provider, request.AdditionalProperties,
            new HashSet<string>(["model", "input", "stream_format"], StringComparer.OrdinalIgnoreCase), legacyMetadata: true);
        var payload = JsonSerializer.SerializeToNode(fields, Json)!.AsObject();
        payload["model"] = request.Model;
        payload["input"] = request.Input;
        if (request.Voice is { } voice) payload["voice"] = voice;
        if (request.ResponseFormat is { } format) payload["response_format"] = format;
        if (request.Speed is { } speed) payload["speed"] = speed;
        if (request.Instructions is { } instructions) payload["instructions"] = instructions;
        return payload;
    }

    internal static MultipartFormDataContent NativeForm(IFormCollection request, string model)
    {
        var form = new MultipartFormDataContent();
        try
        {
            if (request.Files.Count > 1 || request.Files.Any(file => file.Name != "file" || file.Length == 0))
                throw new ProviderRequestException("Expected at most one nonempty file named 'file'.");
            if (request.Files.GetFile("file") is { } file) AddFile(form, "file", file);
            form.Add(new StringContent(model), "model");
            foreach (var (name, values) in request)
                if (!name.Equals("model", StringComparison.OrdinalIgnoreCase))
                    foreach (var value in values)
                        if (value is not null) form.Add(new StringContent(value), name);
            return form;
        }
        catch { form.Dispose(); throw; }
    }

    internal static MultipartFormDataContent SdkForm(string model, Stream audio, string mediaType, string fileName,
        IReadOnlyDictionary<string, JsonElement> fields)
    {
        var form = new MultipartFormDataContent();
        try
        {
            AddFile(form, "file", audio, mediaType, fileName);
            form.Add(new StringContent(model), "model");
            AddFields(form, JsonSerializer.SerializeToNode(fields, Json)!.AsObject());
            return form;
        }
        catch { form.Dispose(); throw; }
    }

    internal static TranscriptionResponse Transcript(string provider, JsonElement raw, string text, string? language, double? duration,
        IEnumerable<TranscriptionSegment> segments, HttpResponseMessage response, JsonElement? job = null)
    {
        var headers = NativeHttp.SafeResponseMetadataHeaders(response);
        var result = !job.HasValue ? raw : JsonSerializer.SerializeToElement(new { job, transcript = raw }, Json);
        return new()
        {
            Text = text, Language = language, DurationInSeconds = duration, Segments = segments,
            ProviderMetadata = new() { [provider] = result },
            Response = new() { Timestamp = DateTime.UtcNow, Body = result, Headers = headers }
        };
    }

    internal static double? Number(JsonElement item, string name)
        => Property(item, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out var number) && double.IsFinite(number) ? number : null;

    internal static IEnumerable<TranscriptionSegment> Segments(JsonElement items, string start, string end)
    {
        foreach (var item in Array(items))
            if (String(item, "text") is { } text && Number(item, start) is { } from && Number(item, end) is { } to)
                yield return new() { Text = text, StartSecond = from, EndSecond = to };
    }

    internal static SpeechProviderResponse Speech(string provider, HttpResponseMessage response, JsonElement? result = null)
    {
        var headers = NativeHttp.SafeResponseMetadataHeaders(response);
        var content = response.Content;
        response.Content = null;
        return new SpeechProviderResponse(content, NativeMediaOptions.Metadata(provider, new { headers, job = result }))
        { ResponseHeaders = headers, ResponseBody = result, StatusCode = response.StatusCode };
    }

    internal static Dictionary<string, string> AudioHeaders(HttpResponseMessage response, params string[] names)
    {
        var headers = NativeHttp.SafeResponseMetadataHeaders(response);
        foreach (var name in names)
            if (response.Headers.TryGetValues(name, out var values)) headers[name] = string.Join(", ", values);
        return headers;
    }

    internal static SpeechProviderResponse BinarySpeech(HttpResponseMessage response, Dictionary<string, string> headers,
        Dictionary<string, JsonElement> metadata, JsonElement? usage)
    {
        if (response.Content.Headers.ContentLength == 0 || response.Content.Headers.ContentType?.MediaType is not { } mime
            || !mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)) throw new IOException("Expected audio from speech provider.");
        var result = new SpeechProviderResponse(response.Content, metadata) { ResponseHeaders = headers, Usage = usage };
        response.Content = null;
        return result;
    }
}
