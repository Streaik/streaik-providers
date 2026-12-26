using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.VidmanAI;

internal sealed partial class VidmanAIProvider : IRerankingProvider, INativeAudioSpeechProvider, ITranscriptionProvider,
    INativeAudioTranscriptionProvider, IRealtimeTokenProvider
{
    internal static bool IsDocument(string model) => model == "vidman-document";

    private async Task<HttpResponseMessage> PostMediaAsync(string path, HttpContent content, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = content };
        ChatAuth()(request.Headers);
        using var client = CreateClient();
        return await NativeHttp.SendAsync(client, request, ct, ErrorText, ErrorCode);
    }

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var documents = request.Documents?.Values ?? default;
        if (documents.ValueKind != JsonValueKind.Array || documents.GetArrayLength() == 0
            || documents.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String))
            throw new ProviderRequestException("Vidman reranking requires an array of document strings.", 422);
        var body = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "model", "query", "documents", "top_n" });
        body["model"] = JsonSerializer.SerializeToElement(request.Model);
        body["query"] = JsonSerializer.SerializeToElement(request.Query);
        body["documents"] = documents;
        if (request.TopN is { } top) body["top_n"] = JsonSerializer.SerializeToElement(top);
        using var client = CreateClient();
        var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "rerank", body, ChatAuth(), headers, Json, ct, ErrorText, ErrorCode);
        if (Property(raw, "results") is not { ValueKind: JsonValueKind.Array } results) throw new JsonException("Missing Vidman rerank results.");
        return new()
        {
            Ranking = results.EnumerateArray().Select(result => new RerankingRanking
            {
                Index = result.GetProperty("index").GetInt32(), RelevanceScore = result.GetProperty("relevance_score").GetDouble()
            }).ToArray(),
            Response = new() { ModelId = String(raw, "model") ?? request.Model, Body = raw,
                Headers = NativeHttp.SafeResponseMetadataHeaders(upstream).Where(pair => pair.Value is not null).ToDictionary(pair => pair.Key, pair => pair.Value!),
                Timestamp = DateTime.UtcNow },
            ProviderMetadata = new() { [Id] = raw }
        };
    }

    private async Task<ChatCompletion> ExtractAsync(ChatCompletionOptions request, CancellationToken ct)
    {
        NativeTextTask.Validate(request);
        var options = NativeDocumentChat.Options(request, Id, ["file"]);
        var fields = JsonSerializer.SerializeToNode(options, Json)!.AsObject();
        fields["model"] = request.Model;
        fields["task"] ??= "digitise";
        var task = String(JsonSerializer.SerializeToElement(fields), "task");
        if (task == "digitise") fields["output_format"] ??= "markdown";
        var files = NativeDocumentChat.Read(request, allowUrl: false);
        var results = new List<object>();
        var extracted = new List<string>();
        foreach (var file in files)
        {
            using var form = EmbeddedAttachment.FromBase64(file.Base64!, file.MediaType ?? "application/octet-stream", file.Filename).Multipart();
            AddFields(form, fields);
            using var upstream = await PostMediaAsync("documents", form, ct);
            var raw = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
            if (raw.ValueKind != JsonValueKind.Object) throw new JsonException("Missing Vidman document result.");
            var content = Property(raw, "content");
            var structured = Property(raw, "fields");
            extracted.Add(task == "extract" && structured.ValueKind == JsonValueKind.Object ? structured.GetRawText()
                : content.ValueKind == JsonValueKind.String ? content.GetString()! : raw.GetRawText());
            results.Add(new { file.Filename, file.MediaType, response = raw });
        }
        return NativeTextTask.Result(request.Model, Id, string.Join("\n\n", extracted), new { files = results });
    }

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true);
        payload.Remove("stream_format");
        if (payload.TryGetValue("voice", out var voice) && (voice.ValueKind == JsonValueKind.Null
            || voice.ValueKind == JsonValueKind.String && string.IsNullOrEmpty(voice.GetString()))) payload.Remove("voice");
        return PostMediaAsync("audio/speech", JsonContent.Create(payload, options: Json), ct);
    }

    public Task<HttpResponseMessage> SpeakNativeAsync(string model, JsonElement request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = JsonNode.Parse(request.GetRawText())!.AsObject();
        payload["model"] = model;
        return PostMediaAsync("audio/speech", JsonContent.Create(payload, options: Json), ct);
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var form = new MultipartFormDataContent();
        var fields = JsonSerializer.SerializeToNode(NativeMediaOptions.Read(Id, options,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "model", "file", "stream", "response_format" }), Json)!.AsObject();
        fields["model"] = model;
        fields["response_format"] = "json";
        if (language is not null) fields["language"] = language;
        AddFields(form, fields);
        AddFile(form, "file", audio, mediaType, fileName);
        using var upstream = await PostMediaAsync("audio/transcriptions", form, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        return new() { Text = String(raw, "text") ?? throw new JsonException("Missing Vidman transcription text."),
            Language = String(raw, "language") ?? language, Segments = [], Response = new() { ModelId = model, Body = raw },
            ProviderMetadata = new() { [Id] = raw } };
    }

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Files.Count != 1 || request.Files.GetFile("file") is not { Length: > 0 } file)
            throw new ProviderRequestException("Vidman transcription requires one audio file.", 422);
        using var form = new MultipartFormDataContent();
        foreach (var (name, values) in request)
            if (!name.Equals("model", StringComparison.OrdinalIgnoreCase) && !name.Equals("file", StringComparison.OrdinalIgnoreCase))
                foreach (var value in values) form.Add(new StringContent(value ?? ""), name);
        form.Add(new StringContent(model), "model");
        AddFile(form, "file", file);
        return await PostMediaAsync("audio/transcriptions", form, ct);
    }

    public async Task<RealtimeTokenResponse> CreateRealtimeTokenAsync(string model, RealtimeTokenRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var config = request.SessionConfig;
        var fields = NativeMediaOptions.ReadScoped(Id, config?.ProviderOptions, new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "model", "ticket", "url", "session_id" });
        fields["model"] = JsonSerializer.SerializeToElement(model);
        var transcription = config?.InputAudioTranscription;
        if (!string.IsNullOrWhiteSpace(transcription?.Language) && !fields.ContainsKey("language"))
            fields["language"] = JsonSerializer.SerializeToElement(transcription.Language);
        if (transcription?.Prompt is { } prompt && !fields.ContainsKey("prompt")) fields["prompt"] = JsonSerializer.SerializeToElement(prompt);
        using var upstream = await PostMediaAsync("audio/realtime/sessions", JsonContent.Create(fields, options: Json), ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        var encoding = String(raw, "encoding");
        var rate = Property(raw, "sample_rate");
        var channels = Property(raw, "channels");
        var duration = Property(raw, "max_duration_seconds");
        if (String(raw, "ticket") is not { Length: > 0 and <= 4096 } ticket || ticket == ApiKey()
            || String(raw, "session_id") is not { Length: > 0 } session
            || String(raw, "url") != "/v1/audio/realtime"
            || !DateTimeOffset.TryParse(String(raw, "expires_at"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var expires)
            || expires <= DateTimeOffset.UtcNow || expires > DateTimeOffset.UtcNow.AddSeconds(65)
            || rate.ValueKind != JsonValueKind.Number || !rate.TryGetInt32(out var hz)
            || (encoding, hz) is not (("pcm16", 16000) or ("mulaw", 8000))
            || channels.ValueKind != JsonValueKind.Number || !channels.TryGetInt32(out var count) || count != 1
            || duration.ValueKind != JsonValueKind.Number || !duration.TryGetInt32(out var max) || max <= 0)
            throw new JsonException("Invalid Vidman live transcription session.");
        return new() { Token = ticket, Url = "wss://api.vidman.ai/v1/audio/realtime", ExpiresAt = expires.ToUnixTimeSeconds() };
    }
}
