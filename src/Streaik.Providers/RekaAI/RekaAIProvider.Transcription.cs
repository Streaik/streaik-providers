using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.Core.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.RekaAI;

internal sealed partial class RekaAIProvider
{
    private const string TranscriptionInstruction = "Transcribe the supplied audio faithfully. Return only the transcript, with no preamble, labels, commentary, or formatting.";
    private static readonly string[] Unsupported = ["language", "timestamp_granularities", "timestamp_granularities[]", "sampling_rate", "target_language", "is_translate", "return_translation_audio", "max_tokens"];
    private static readonly HashSet<string> TranscriptionReserved = new(StringComparer.OrdinalIgnoreCase)
        { "model", "messages", "file", "audio", "audio_url", "stream", "response_format" };

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = ApiKey();
        var (body, warnings) = await TranscriptionBodyAsync(model, audio, mediaType, language, options, false, ct);
        using var client = CreateClient();
        var (reply, upstreamHeaders) = await NativeHttp.PostJsonAsync(client, ChatEndpointPath, body, Authenticate(key), headers, Json, ct);
        var text = Transcript(reply, "message");
        if (string.IsNullOrWhiteSpace(text)) throw new JsonException("Reka did not return transcription text.");
        var raw = NativeMediaOptions.SafeResult(reply, key);
        return new()
        {
            Text = text, Segments = [], Warnings = warnings,
            Response = new() { Body = raw, Headers = NativeHttp.SafeResponseMetadataHeaders(upstreamHeaders)
                .Where(header => header.Value is not null).ToDictionary(header => header.Key, header => header.Value!, StringComparer.OrdinalIgnoreCase) },
            ProviderMetadata = NativeMediaOptions.Metadata(Id, new { raw, usage = raw.TryGetProperty("usage", out var usage) ? (JsonElement?)usage : null })
        };
    }

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection form, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var file = form.Files.GetFile("file") ?? throw new ProviderRequestException("An audio file is required.");
        var format = form["response_format"].ToString();
        var stream = form["stream"] == "true";
        if (format is not ("" or "json" or "text" or "verbose_json" or "srt" or "vtt") || stream && format is not ("" or "json"))
            throw new ProviderRequestException("Unsupported Reka transcription response format.");
        var options = new Dictionary<string, JsonElement>();
        foreach (var (name, values) in form)
        {
            if (TranscriptionReserved.Contains(name) || name == "language") continue;
            var text = values.ToString();
            if (name is Id or "providerOptions" or "temperature")
            {
                try { options[name] = JsonSerializer.Deserialize<JsonElement>(text); }
                catch (JsonException) { throw new ProviderRequestException($"'{name}' must be valid JSON."); }
            }
            else options[name] = JsonSerializer.SerializeToElement(text);
        }
        await using var audio = file.OpenReadStream();
        if (!stream)
        {
            var result = await TranscribeAsync(model, audio, file.ContentType, file.FileName, form["language"], options, headers, ct);
            return new(HttpStatusCode.OK) { Content = format switch
            {
                "text" or "srt" => new StringContent(result.Text, Encoding.UTF8, "text/plain"),
                "vtt" => new StringContent(result.Text, Encoding.UTF8, "text/vtt"),
                "verbose_json" => JsonContent.Create(new { text = result.Text, segments = System.Array.Empty<object>() }),
                _ => JsonContent.Create(new { text = result.Text })
            } };
        }
        var (body, _) = await TranscriptionBodyAsync(model, audio, file.ContentType, form["language"], options, true, ct);
        using var client = CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, ChatEndpointPath) { Content = JsonContent.Create(body, options: Json) };
        ChatAuth()(request.Headers);
        request.Headers.Accept.ParseAdd("text/event-stream");
        NativeHttp.ApplyHeaders(request, headers);
        var upstream = await NativeHttp.SendAsync(client, request, ct);
        if (upstream.Content.Headers.ContentType?.MediaType != "text/event-stream")
        {
            upstream.Dispose();
            throw new IOException("Expected a Reka transcription event stream.");
        }
        return new(HttpStatusCode.OK) { Content = new TranscriptStream(upstream) };
    }

    private static async Task<(Dictionary<string, JsonElement> Body, List<object> Warnings)> TranscriptionBodyAsync(string model, Stream audio, string mediaType,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, bool stream, CancellationToken ct)
    {
        if (!MediaTypeHeaderValue.TryParse(mediaType, out var parsed) || parsed.MediaType is not { } type || !type.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
            throw new ProviderRequestException("Reka transcription requires an audio MIME type.");
        var payload = NativeMediaOptions.Read(Id, options, TranscriptionReserved);
        var warnings = new List<object>();
        foreach (var name in Unsupported)
        {
            var supplied = name == "language" && !string.IsNullOrWhiteSpace(language);
            foreach (var field in payload.Keys.Where(field => field.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray())
            {
                supplied |= payload[field].ValueKind != JsonValueKind.Null;
                payload.Remove(field);
            }
            if (supplied) warnings.Add(new { type = "unsupported", feature = name });
        }
        var instruction = TranscriptionInstruction;
        foreach (var field in payload.Keys.Where(field => field.Equals("prompt", StringComparison.OrdinalIgnoreCase)).ToArray())
        {
            if (payload[field].ValueKind is not (JsonValueKind.String or JsonValueKind.Null)) throw new ProviderRequestException("Reka prompt must be a string.");
            if (payload[field].GetString()?.Trim() is { Length: > 0 } prompt) instruction = $"{TranscriptionInstruction}\n\nAdditional transcription instructions: {prompt}";
            payload.Remove(field);
        }
        var encoded = await BoundedBase64Async(audio, 25 * 1024 * 1024, ct);
        NativeMediaOptions.Set(payload, "model", model);
        NativeMediaOptions.Set(payload, "stream", stream);
        NativeMediaOptions.Set(payload, "messages", new[] { new { role = "user", content = new object[]
        { new { type = "audio_url", audio_url = $"data:{type};base64,{encoded}" }, new { type = "text", text = instruction } } } });
        return (payload, warnings);
    }

    private static string? Transcript(JsonElement body, string field)
    {
        if (Property(body, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            throw new IOException("Reka returned a transcription error.");
        foreach (var choice in Array(Property(body, "choices")))
        {
            var content = Property(Property(choice, field), "content");
            var text = content.ValueKind == JsonValueKind.String ? content.GetString()
                : string.Concat(Array(content).Where(part => String(part, "type") == "text").Select(part => String(part, "text")));
            if (text is { Length: > 0 }) return text;
        }
        return null;
    }

    private sealed class TranscriptStream : HttpContent
    {
        private readonly HttpResponseMessage upstream;
        internal TranscriptStream(HttpResponseMessage upstream) { this.upstream = upstream; Headers.ContentType = new("text/event-stream"); }
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => SerializeToStreamAsync(stream, context, CancellationToken.None);
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
        {
            string? completed = null;
            var text = new StringBuilder();
            await foreach (var chunk in NativeHttp.ReadSseAsync<JsonElement>(upstream, Json, _ => false, ct))
            {
                if (Transcript(chunk, "delta") is { } delta)
                {
                    text.Append(delta);
                    await WriteAsync(new OpenAITranscriptionTextDelta { Delta = delta });
                }
                else completed = Transcript(chunk, "message") ?? completed;
            }
            var final = completed ?? text.ToString();
            if (string.IsNullOrWhiteSpace(final)) throw new JsonException("Reka did not stream transcription text.");
            await WriteAsync(new OpenAITranscriptionTextDone { Text = final });

            async Task WriteAsync<T>(T part)
            {
                await stream.WriteAsync(Encoding.UTF8.GetBytes($"data: {JsonSerializer.Serialize(part, Json)}\n\n"), ct);
                await stream.FlushAsync(ct);
            }
        }
        protected override void Dispose(bool disposing) { if (disposing) upstream.Dispose(); base.Dispose(disposing); }
    }
}
