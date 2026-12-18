using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class SonexLabsRegistration
{
    public const string Id = "sonexlabs";

    public static IServiceCollection AddSonexLabs(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, Id, "https://api.sonexlabs.com/");
        return services.AddProvider<SonexLabsProvider>(Id, "Idempotency-Key");
    }
}

internal sealed partial class SonexLabsProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, SonexLabsRegistration.Id, "v1/"), INativeChatOptionsProvider,
        IChatAudioRoutingProvider, IStreamingSpeechProvider, ITranscriptionProvider, IStreamingTranscriptionProvider
{
    private const string Id = SonexLabsRegistration.Id;
    private const string Panini = "panini", Valmiki = "valmiki";
    private static readonly HashSet<string> SpeechReserved = new(StringComparer.OrdinalIgnoreCase)
        { "model", "text", "input", "voice", "response_format", "stream_format", "stream", "instructions" };
    internal static readonly string[] SpeechHeaders = ["X-Chars-Billed", "X-Request-Id", "X-Voice-Fallback", "X-Voice-Fallback-Reason"];

    public bool IsSpeechModel(string model) => model == Panini || model.StartsWith(Panini + "/", StringComparison.Ordinal) && model.Length > Panini.Length + 1;
    public bool IsTranscriptionModel(string model) => model == Valmiki;

    protected override void PrepareCompatibleRequest(ChatCompletionOptions request)
    {
        base.PrepareCompatibleRequest(request);
        foreach (var message in request.Messages)
        {
            if (message.Content.Parts is { } parts)
            {
                if (parts.Any(part => part is not ChatMessageTextPart))
                    throw new ProviderRequestException("Vyas accepts only text message content.", 422);
                message.Content = ChatMessageContentExtensions.ToText(message.Content)!;
            }
            else if (message.Content.Kind == ChatMessageContentKind.Undefined && message.Role == "assistant")
                message.Content = ChatMessageContent.Null;
        }
    }

    public override Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => base.CompleteChatAsync(request, WithoutIdempotency(headers), ct);

    public override IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => base.StreamChatAsync(request, WithoutIdempotency(headers), ct);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (model.Id == "vyas") model.Type = "language";
            yield return model;
        }
        yield return new() { Id = Panini, Name = "Panini", Type = "speech", OwnedBy = Id };
        yield return new() { Id = Valmiki, Name = "Valmiki", Type = "transcription", OwnedBy = Id };

        using var client = CreateClient();
        var voices = await NativeHttp.GetAsync<JsonElement>(client, CompatiblePath("voices"), Bearer(key), ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var voice in Array(voices))
        {
            if (String(voice, "id") is not { Length: > 0 } id || !seen.Add(id)) continue;
            var tags = Array(Property(voice, "tags")).Concat(Array(Property(voice, "languages")))
                .Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString()!)
                .Concat(new[] { String(voice, "language"), String(voice, "gender"), String(voice, "type") }.OfType<string>());
            yield return new() { Id = $"{Panini}/{id}", Name = String(voice, "name") ?? id, Type = "speech", OwnedBy = Id,
                Tags = ["voice"], Description = string.Join(", ", tags.Distinct(StringComparer.OrdinalIgnoreCase)),
                Created = DateTimeOffset.TryParse(String(voice, "created_at"), out var created) ? created.ToUnixTimeSeconds() : null };
        }
    }

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, false, headers, ct);

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, true, headers, ct);

    private async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, bool stream, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("Sonex Labs speech uses Panini.", 422);
        if (!string.IsNullOrWhiteSpace(request.Instructions)) throw new ProviderRequestException("Panini does not accept synthesis instructions.", 422);
        var limit = stream ? 20_000 : 5_000;
        if (string.IsNullOrWhiteSpace(request.Input) || request.Input.EnumerateRunes().Count() > limit)
            throw new ProviderRequestException($"Panini requires between 1 and {limit} characters.", 422);

        var body = NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechReserved);
        var voice = request.Model.Length > Panini.Length ? request.Model[(Panini.Length + 1)..] : request.Voice;
        if (!string.IsNullOrWhiteSpace(voice)) NativeMediaOptions.Set(body, "voice_id", voice);
        if (request.Speed is { } speed) NativeMediaOptions.Set(body, "speed", speed);
        var format = request.ResponseFormat?.ToLowerInvariant()
            ?? (body.TryGetValue("output_format", out var nativeFormat) && nativeFormat.ValueKind == JsonValueKind.String ? nativeFormat.GetString() : null);
        if (stream)
        {
            if (request.ResponseFormat is not (null or "wav" or "audio/wav"))
                throw new ProviderRequestException("Panini streaming returns WAV audio only.", 422);
            body.Remove("output_format"); // Ignored upstream; WAV includes the header followed by PCM.
            format = "wav";
        }
        else if (request.ResponseFormat is not null)
        {
            format = format switch { "audio/wav" => "wav", "audio/mpeg" => "mp3", "audio/ogg" => "ogg", "audio/opus" => "opus", "audio/basic" => "mulaw", _ => format };
            NativeMediaOptions.Set(body, "output_format", format);
        }
        NativeMediaOptions.Set(body, "text", request.Input);

        var key = ApiKey();
        using var client = CreateClient();
        using var upstream = await SendAsync(client, HttpMethod.Post, CompatiblePath(stream ? "speech/stream" : "speech"), JsonContent.Create(body, options: Json),
            "Bearer", key, stream ? headers : WithoutIdempotency(headers), ct);
        var type = upstream.Content.Headers.ContentType?.MediaType;
        if (stream ? type != "audio/wav" : type?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) != true && type != "application/octet-stream")
            throw new IOException("Panini returned an unexpected audio content type.");
        var responseHeaders = NativeHttp.SafeResponseMetadataHeaders(upstream);
        foreach (var name in SpeechHeaders)
            if (upstream.Headers.TryGetValues(name, out var values)) responseHeaders[name] = string.Join(", ", values);
        foreach (var (name, value) in responseHeaders)
            if (value.Contains(key, StringComparison.Ordinal)) responseHeaders[name] = "[redacted]";
        var result = new SpeechProviderResponse(upstream.Content, NativeMediaOptions.Metadata(Id, new
        {
            headers = responseHeaders, audioFormat = format ?? "wav",
            chars_billed_is_authorized = stream && responseHeaders.ContainsKey("X-Chars-Billed") ? (bool?)true : null
        })) { StatusCode = upstream.StatusCode };
        foreach (var name in SpeechHeaders)
            if (responseHeaders.TryGetValue(name, out var value)) result.Headers.TryAddWithoutValidation(name, value);
        upstream.Content = null;
        return result;
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Sonex Labs transcription uses Valmiki.", 422);
        if (audio.CanSeek && audio.Length - audio.Position > 10 * 1024 * 1024)
            throw new ProviderRequestException("Valmiki accepts at most 10 MB of audio.", 413);
        // Valmiki detects language automatically; the only supported multipart field is the file.
        using var form = new MultipartFormDataContent();
        AddFile(form, "file", audio, mediaType, fileName);
        var key = ApiKey();
        using var client = CreateClient();
        using var response = await SendAsync(client, HttpMethod.Post, CompatiblePath("transcribe"), form, "Bearer", key, headers, ct);
        var body = NativeMediaOptions.SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key);
        var duration = Property(body, "duration_seconds");
        return new() { Text = String(body, "text") ?? throw new JsonException("Valmiki returned no transcript field."),
            DurationInSeconds = duration.ValueKind == JsonValueKind.Number ? duration.GetDouble() : null,
            ProviderMetadata = NativeMediaOptions.Metadata(Id, body), Response = new() { Headers = NativeHttp.SafeResponseMetadataHeaders(response) } };
    }

    private static IReadOnlyDictionary<string, string> WithoutIdempotency(IReadOnlyDictionary<string, string> headers)
        => headers.Where(header => !header.Key.Equals("Idempotency-Key", StringComparison.OrdinalIgnoreCase)).ToDictionary();
}
