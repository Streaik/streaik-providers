using System.Buffers.Binary;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Streaik.Core.Models;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class PawaAIProvider : IEmbeddingMetadataProvider, IStreamingSpeechProvider, ITranscriptionProvider, INativeAudioTranscriptionProvider
{
    private static readonly HashSet<string> EmbeddingControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "sentences", "encoding_format", "dimensions", "stream" };
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "text", "response_format", "stream_format", "stream" };
    private static readonly HashSet<string> TranscriptControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "file", "files", "audio", "response_format", "stream" };

    public async Task<OpenAIEmbeddingResponse> EmbedAsync(OpenAIEmbeddingRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => (await EmbedWithMetadataAsync(request, headers, ct)).Result;

    public async Task<(OpenAIEmbeddingResponse Result, JsonElement Body, Dictionary<string, string?> Headers)> EmbedWithMetadataAsync(
        OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        string[] input = request.Input.ValueKind switch
        {
            JsonValueKind.String => [request.Input.GetString()!],
            JsonValueKind.Array => request.Input.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String ? item.GetString()!
                : throw new ProviderRequestException("PawaAI embeddings require string inputs.")).ToArray(),
            _ => throw new ProviderRequestException("PawaAI embeddings require string inputs.")
        };
        if (input.Length == 0 || input.Any(string.IsNullOrWhiteSpace)) throw new ProviderRequestException("PawaAI embedding inputs cannot be blank.");
        if (request.EncodingFormat is not (null or "float" or "base64")) throw new ProviderRequestException("Unsupported embedding encoding.");
        var options = NativeFields(request.AdditionalProperties, EmbeddingControls);
        Set(options, "model", request.Model);
        Set(options, "sentences", input);
        options.TryAdd("lang", JsonSerializer.SerializeToElement("multi"));
        var key = ApiKey();
        using var client = CreateClient();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "vectors/embedding", options, Bearer(key), headers, Json, ct);
        var vectors = Property(Property(raw, "data"), "embeddings");
        if (vectors.ValueKind != JsonValueKind.Array || vectors.GetArrayLength() != input.Length)
            throw new JsonException("PawaAI did not return one embedding per input.");
        var data = vectors.EnumerateArray().Select((vector, index) =>
        {
            if (vector.ValueKind != JsonValueKind.Array || vector.GetArrayLength() == 0) throw new JsonException("Invalid PawaAI embedding vector.");
            var bytes = request.EncodingFormat == "base64" ? new byte[checked(vector.GetArrayLength() * sizeof(float))] : null;
            var offset = 0;
            foreach (var entry in vector.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Number || !entry.TryGetSingle(out var number) || !float.IsFinite(number))
                    throw new JsonException("Invalid PawaAI embedding value.");
                if (bytes is not null) BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(offset, sizeof(float)), number);
                offset += sizeof(float);
            }
            return new OpenAIEmbeddingData { Index = index, Embedding = bytes is null ? vector : JsonSerializer.SerializeToElement(Convert.ToBase64String(bytes)) };
        }).ToArray();
        return (new() { Model = request.Model, Data = data, Usage = new() { PromptTokens = 0, TotalTokens = 0 } },
            SafeResult(raw, key), NativeHttp.SafeResponseMetadataHeaders(upstream));
    }

    // The same binary endpoint is used for buffered and SSE callers; the gateway frames the audio itself.
    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("PawaAI speech requires text.");
        var payload = NativeFields(request.AdditionalProperties, SpeechControls);
        Set(payload, "model", request.Model);
        Set(payload, "text", request.Input);
        var voice = !string.IsNullOrWhiteSpace(request.Voice) ? request.Voice : OptionString(payload, "voice") ?? "ame";
        Set(payload, "voice", voice);
        var key = ApiKey();
        using var client = CreateClient();
        using var response = await SendAsync(client, HttpMethod.Post, "voice/text-to-speech", JsonContent.Create(payload, options: Json), "Bearer", key, headers, ct);
        var originalType = response.Content.Headers.ContentType?.MediaType;
        if (originalType is not (null or "application/octet-stream") && !originalType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
            throw new JsonException("PawaAI did not return speech audio.");
        var content = response.Content;
        await content.LoadIntoBufferAsync(32 * 1024 * 1024, ct);
        if (content.Headers.ContentLength == 0) throw new JsonException("PawaAI returned empty speech audio.");
        content.Headers.ContentType = new MediaTypeHeaderValue("audio/mpeg");
        response.Content = null;
        return new SpeechProviderResponse(content, Metadata(Id, new { model = request.Model, voice, audioFormat = "mp3", headers = NativeHttp.SafeResponseMetadataHeaders(response) }));
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = NativeFields(options, TranscriptControls);
        Set(fields, "model", model);
        var selectedLanguage = string.IsNullOrWhiteSpace(language) ? OptionString(fields, "language") ?? "English" : language;
        Set(fields, "language", selectedLanguage);
        fields.TryAdd("is_speaker_diarization", JsonSerializer.SerializeToElement(false));
        using var form = new MultipartFormDataContent();
        var bytes = Convert.FromBase64String(await BoundedBase64Async(audio, 32 * 1024 * 1024, ct));
        var attachment = EmbeddedAttachment.Create(bytes, mediaType, fileName);
        var file = new ByteArrayContent(attachment.Bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue(attachment.MediaType);
        form.Add(file, "files", attachment.Filename);
        AddMultipartFields(form, fields);
        var key = ApiKey();
        using var client = CreateClient();
        using var response = await SendAsync(client, HttpMethod.Post, "voice/speech-to-text", form, "Bearer", key, headers, ct);
        var raw = SafeResult(await response.Content.ReadFromJsonAsync<JsonElement>(Json, ct), key);
        var transcript = Property(Property(raw, "data"), "transcriptions");
        var text = transcript.ValueKind switch
        {
            JsonValueKind.String => transcript.GetString()!,
            JsonValueKind.Array => string.Join('\n', Array(transcript).Select(item => String(item, "transcript")).Where(value => !string.IsNullOrWhiteSpace(value))),
            JsonValueKind.Object when String(transcript, "transcript") is { } single => single,
            _ => throw new JsonException("PawaAI omitted its transcription output.")
        };
        return new() { Text = text, Language = String(Property(raw, "data"), "language") ?? selectedLanguage, ProviderMetadata = Metadata(Id, raw),
            Response = new() { ModelId = model, Body = raw, Headers = NativeHttp.SafeResponseMetadataHeaders(response) } };
    }

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var file = request.Files.GetFile("file") ?? throw new ProviderRequestException("PawaAI requires an audio file.");
        var format = request["response_format"].ToString();
        var stream = string.Equals(request["stream"], "true", StringComparison.OrdinalIgnoreCase);
        if (format is not ("" or "json" or "text" or "verbose_json") || stream && format is not ("" or "json"))
            throw new ProviderRequestException("Unsupported PawaAI transcription response format.");
        var options = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (name, value) in request)
        {
            if (TranscriptControls.Contains(name)) continue;
            try
            {
                options[name] = name is "providerOptions" or "providerMetadata" or Id
                    ? JsonSerializer.Deserialize<JsonElement>(value.ToString()) : JsonSerializer.SerializeToElement(value.ToString());
            }
            catch (JsonException) { throw new ProviderRequestException($"Invalid PawaAI multipart option '{name}'."); }
        }
        await using var audio = file.OpenReadStream();
        var result = await TranscribeAsync(model, audio, file.ContentType, file.FileName, request["language"], options, headers, ct);
        HttpContent content;
        if (stream)
        {
            // PawaAI returns a complete transcript, not native deltas.
            var delta = result.Text.Length == 0 ? "" : $"data: {JsonSerializer.Serialize(new OpenAITranscriptionTextDelta { Delta = result.Text }, Json)}\n\n";
            var done = JsonSerializer.Serialize(new OpenAITranscriptionTextDone { Text = result.Text }, Json);
            content = new StringContent($"{delta}data: {done}\n\n", Encoding.UTF8, "text/event-stream");
        }
        else content = format switch
        {
            "text" => new StringContent(result.Text, Encoding.UTF8, "text/plain"),
            "verbose_json" => JsonContent.Create(new OpenAITranscriptionVerboseResponse
                { Text = result.Text, Language = result.Language ?? "", Duration = result.DurationInSeconds ?? 0 }, options: Json),
            _ => JsonContent.Create(new OpenAITranscriptionResponse { Text = result.Text }, options: Json)
        };
        return new(System.Net.HttpStatusCode.OK) { Content = content };
    }

    private static string? OptionString(Dictionary<string, JsonElement> options, string name)
        => options.GetValueOrDefault(name) switch
        {
            { ValueKind: JsonValueKind.String } value when !string.IsNullOrWhiteSpace(value.GetString()) => value.GetString(),
            { ValueKind: JsonValueKind.String or JsonValueKind.Null or JsonValueKind.Undefined } => null,
            _ => throw new ProviderRequestException($"PawaAI '{name}' must be a string.")
        };
}
