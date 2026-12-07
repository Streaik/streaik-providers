using System.Globalization;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class CallMissedProvider : IImageProvider, IStreamingImagesProvider, ISpeechProvider, ITranscriptionProvider, IRealtimeTokenProvider
{
    private static readonly HashSet<string> ImageControls = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "prompt", "stream", "n", "size", "partial_images", "image", "files", "images", "mask"
    };
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase) { "model", "input", "stream", "stream_format" };
    private static readonly HashSet<string> TranscriptionControls = new(StringComparer.OrdinalIgnoreCase) { "model", "file", "stream" };

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Prompt)) throw new ProviderRequestException("CallMissed requires an image prompt.");
        var fields = NativeMediaOptions.Read(Id, request.AdditionalProperties, ImageControls);
        NativeMediaOptions.Set(fields, "model", request.Model);
        NativeMediaOptions.Set(fields, "prompt", request.Prompt);
        NativeMediaOptions.Set(fields, "n", request.N ?? 1);
        if (request.Size is not null) NativeMediaOptions.Set(fields, "size", request.Size);
        var payload = ToObject(request);
        // Keep typed generation parameters as well as scoped provider options; upstream only supports buffered generation.
        foreach (var (name, value) in NativeMediaOptions.Read(Id, payload.Deserialize<Dictionary<string, JsonElement>>(Json), ImageControls))
            if (!fields.ContainsKey(name)) fields[name] = value;
        fields.TryAdd("response_format", JsonSerializer.SerializeToElement("b64_json"));

        var key = ApiKey();
        using var client = CreateClient();
        var (body, _) = await NativeHttp.PostJsonAsync(client, "images/generations", fields, Bearer(key), headers, Json, ct);
        var result = CompatibleImageGeneration.ReadResult(NativeMediaOptions.SafeResult(body, key), Id,
            request.OutputFormat ?? "png", wrapProviderMetadata: true);
        using var assets = CreateClient(Assets);
        await CompatibleImageGeneration.InlineImagesAsync(assets, result, ct);
        return result;
    }

    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("CallMissed does not support image edits.", 422);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => CompatibleImageGeneration.CompleteBatchAsync(GenerateImageAsync(request, headers, ct), edit: false, ct);

    public IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("CallMissed does not support image edits.", 422);

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("CallMissed requires speech input.");
        if (request.StreamFormat is not (null or "audio")) throw new ProviderRequestException("CallMissed requires buffered speech synthesis.");
        var fields = NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechControls);
        string? Option(string name) => fields.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        var format = SpeechWire.Format(request.ResponseFormat ?? Option("response_format"));
        NativeMediaOptions.Set(fields, "model", request.Model);
        NativeMediaOptions.Set(fields, "input", request.Input);
        NativeMediaOptions.Set(fields, "voice", request.Voice ?? Option("voice") ?? "alloy");
        NativeMediaOptions.Set(fields, "response_format", format);
        if (request.Speed is not null) NativeMediaOptions.Set(fields, "speed", request.Speed);
        var auth = ChatAuth();
        return SpeechWire.SendAsync(CreateClient(), Id, fields, auth, headers, format, sse: false, ct);
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = ApiKey();
        using var form = new MultipartFormDataContent();
        AddFile(form, "file", audio, mediaType, fileName);
        form.Add(new StringContent(model), "model");
        var fields = NativeMediaOptions.Read(Id, options, TranscriptionControls);
        if (!string.IsNullOrWhiteSpace(language)) NativeMediaOptions.Set(fields, "language", language);
        foreach (var (name, value) in fields)
            if (value.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
                form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);

        using var client = CreateClient();
        using var response = await SendAsync(client, HttpMethod.Post, "audio/transcriptions", form, "Bearer", key, headers, ct);
        var body = NativeMediaOptions.SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key);
        var segments = Array(Property(body, "segments")).Select(segment =>
        {
            var start = Number(segment, "start") ?? Number(segment, "start_second") ?? 0;
            var end = Number(segment, "end") ?? Number(segment, "end_second") ?? start;
            return new TranscriptionSegment { Text = String(segment, "text") ?? "", StartSecond = start, EndSecond = Math.Max(start, end) };
        }).ToArray();
        var text = String(body, "text") ?? (Property(body, "segments").ValueKind == JsonValueKind.Array
            ? string.Join(" ", segments.Select(segment => segment.Text)) : throw new JsonException("CallMissed returned no transcript."));
        return new()
        {
            Text = text, Language = String(body, "language"), Segments = segments,
            DurationInSeconds = Number(body, "duration") ?? Number(Property(body, "usage"), "seconds"),
            ProviderMetadata = NativeMediaOptions.Metadata(Id, body),
            Response = new() { Timestamp = DateTime.UtcNow, Body = body, Headers = NativeHttp.SafeResponseMetadataHeaders(response) }
        };
    }

    public async Task<RealtimeTokenResponse> CreateRealtimeTokenAsync(string model, RealtimeTokenRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        RealtimeOptions.ValidateNativeConfig(request.SessionConfig);
        var fields = RealtimeOptions.Read(request, Id).Deserialize<Dictionary<string, JsonElement>>(Json);
        var payload = NativeMediaOptions.Read(Id, fields, TranscriptionControls);
        NativeMediaOptions.Set(payload, "model", model);
        var key = ApiKey();
        using var client = CreateClient();
        var result = await NativeHttp.PostAsync<Dictionary<string, JsonElement>, JsonElement>(client, "voice/sessions", payload,
            Bearer(key), headers, Json, ct);
        var token = String(result, "value") ?? String(result, "token") ?? String(result, "livekit_token") ?? String(result, "client_secret");
        if (string.IsNullOrWhiteSpace(token) || token == key) throw new JsonException("CallMissed returned no LiveKit token.");
        var url = String(result, "ws_url") ?? String(result, "wsUrl");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "wss" || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0
            || url!.Contains(key, StringComparison.Ordinal)) throw new JsonException("CallMissed returned no valid LiveKit URL.");
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var expiry = Number(result, "expires_at") ?? (now + (Number(result, "expires_in") ?? 600));
        if (expiry < 0 || expiry > DateTimeOffset.MaxValue.ToUnixTimeSeconds()) throw new JsonException("CallMissed returned an invalid token expiry.");
        return new() { Token = token, Url = url, ExpiresAt = (long)expiry };
    }

    private static double? Number(JsonElement element, string field)
    {
        var value = Property(element, field);
        return (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var n)
            || value.ValueKind == JsonValueKind.String && double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out n))
            && double.IsFinite(n) ? n : null;
    }
}
