using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Core.Models;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Nabrah;

public static class NabrahRegistration
{
    public static IServiceCollection AddNabrah(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, NabrahProvider.Id, "https://api.nabrah.ai/");
        return services.AddProvider<NabrahProvider>(NabrahProvider.Id);
    }
}

internal sealed class NabrahProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IStreamingSpeechProvider, ITranscriptionProvider, INativeAudioTranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "nabrah";
    private const string SpeechModel = "nabrah_tts_v1", TranscriptionModel = "transcription";
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase) { "model", "input", "stream", "stream_format" };
    private static readonly HashSet<string> TranscriptionControls = new(StringComparer.OrdinalIgnoreCase) { "model", "file", "audio_file", "response_format", "stream" };

    public bool IsSpeechModel(string model) => model == SpeechModel;
    public bool IsTranscriptionModel(string model) => model == TranscriptionModel;
    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct) => StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct);

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, false, headers, ct);

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, true, headers, ct);

    private async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, bool stream, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model) || string.IsNullOrWhiteSpace(request.Input))
            throw new ProviderRequestException("Nabrah speech requires a speech model and nonempty input.");

        var payload = Options(request.AdditionalProperties, SpeechControls);
        NativeMediaOptions.Set(payload, "model", request.Model);
        NativeMediaOptions.Set(payload, "input", request.Input);
        NativeMediaOptions.Set(payload, "stream", stream);
        if (request.Voice is { Length: > 0 } voice) NativeMediaOptions.Set(payload, "voice", voice);
        if (request.Speed is { } speed) NativeMediaOptions.Set(payload, "speed", speed);
        if (request.ResponseFormat is { Length: > 0 } format) NativeMediaOptions.Set(payload, "response_format", format);
        else if (!payload.ContainsKey("response_format")) NativeMediaOptions.Set(payload, "response_format", "mp3");
        if (payload["response_format"].ValueKind != JsonValueKind.String || payload["response_format"].GetString() is not { Length: > 0 } output)
            throw new ProviderRequestException("Nabrah response_format must be a nonempty string.");

        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var outbound = Request(HttpMethod.Post, "api/ext/tts/generations", key, headers, JsonContent.Create(payload, options: Json));
        var upstream = await NativeHttp.SendAsync(client, outbound, ct);
        var mime = upstream.Content.Headers.ContentType?.MediaType;
        if (upstream.Content.Headers.ContentLength is 0 || mime is not null && !mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)
            && mime != "application/octet-stream")
        {
            upstream.Dispose();
            throw new JsonException("Nabrah did not return speech audio.");
        }
        if (mime is null or "application/octet-stream")
            upstream.Content.Headers.ContentType = new(output.ToLowerInvariant() switch
            {
                "mp3" => "audio/mpeg", "wav" => "audio/wav", "pcm" => "audio/pcm", _ => "application/octet-stream"
            });
        return upstream;
    }

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var file = request.Files.GetFile("file") ?? throw new ProviderRequestException("Nabrah transcription requires an audio file.");
        var format = request["response_format"].ToString();
        var stream = request["stream"].ToString() switch
        {
            "" or "false" => false, "true" => true, _ => throw new ProviderRequestException("Invalid transcription stream option.")
        };
        if (format is not ("" or "json" or "text" or "verbose_json") || stream && format is not ("" or "json"))
            throw new ProviderRequestException("Nabrah transcription supports json, text and verbose_json; streaming requires JSON.");

        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (name, values) in request)
        {
            if (TranscriptionControls.Contains(name)) continue;
            if (name is Id or "providerOptions" or "providerMetadata")
            {
                if (values.Count != 1) throw new ProviderRequestException("Nabrah option envelopes must not be repeated.");
                try { fields[name] = JsonSerializer.Deserialize<JsonElement>(values.ToString()); }
                catch (JsonException) { throw new ProviderRequestException("Nabrah multipart option envelopes must contain valid JSON."); }
            }
            else fields[name] = values.Count == 1 ? JsonSerializer.SerializeToElement(values[0]) : JsonSerializer.SerializeToElement(values.ToArray());
        }

        await using var audio = file.OpenReadStream();
        var result = await TranscribeAsync(model, audio, file.ContentType, file.FileName, null, fields, headers, ct);
        HttpContent content = stream ? new StringContent(
                (result.Text.Length == 0 ? "" : Frame(new OpenAITranscriptionTextDelta { Delta = result.Text }))
                + Frame(new OpenAITranscriptionTextDone { Text = result.Text }), Encoding.UTF8, "text/event-stream")
            : format == "text" ? new StringContent(result.Text, Encoding.UTF8, "text/plain")
            : format == "verbose_json" ? JsonContent.Create(new OpenAITranscriptionVerboseResponse
                { Text = result.Text, Language = result.Language ?? "", Duration = result.DurationInSeconds ?? 0 }, options: Json)
            : JsonContent.Create(new OpenAITranscriptionResponse { Text = result.Text }, options: Json);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };

        static string Frame<T>(T value) => $"data: {JsonSerializer.Serialize(value, Json)}\n\n";
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Select the Nabrah transcription model.");
        var fields = Options(options, TranscriptionControls);
        if (!string.IsNullOrWhiteSpace(language)) NativeMediaOptions.Set(fields, "language", language);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromHours(3));
        var token = deadline.Token;
        try
        {
            (JsonElement Body, Dictionary<string, string> Headers) job;
            using (var form = new MultipartFormDataContent())
            {
                AddFile(form, "audio_file", audio, mediaType, fileName);
                foreach (var (name, value) in fields)
                    if (value.ValueKind == JsonValueKind.Array)
                        foreach (var item in value.EnumerateArray()) AddField(form, name, item);
                    else AddField(form, name, value);
                job = await ReadJobAsync(HttpMethod.Post, "api/ext/stt/async-transcribe", form);
            }

            var jobId = String(job.Body, "id");
            if (jobId is not { Length: > 0 and <= 256 } || jobId.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not ('_' or '-')))
                throw new JsonException("Nabrah did not return a valid transcription job ID.");
            while (true)
            {
                switch (String(job.Body, "status"))
                {
                    case "completed":
                        var body = NativeMediaOptions.SafeResult(job.Body, key);
                        var result = Property(body, "result");
                        var text = String(result, "text_result") ?? throw new JsonException("Nabrah omitted completed transcription text.");
                        var duration = Property(result, "audio_duration");
                        return new TranscriptionResponse
                        {
                            Text = text, Language = String(result, "language"), Segments = [],
                            DurationInSeconds = duration.ValueKind == JsonValueKind.Number && duration.TryGetDouble(out var seconds) && double.IsFinite(seconds) && seconds >= 0 ? seconds : null,
                            ProviderMetadata = NativeMediaOptions.Metadata(Id, body),
                            Response = new() { ModelId = $"{Id}/{model}", Body = body, Headers = job.Headers, Timestamp = DateTime.UtcNow }
                        };
                    case "failed" or "canceled" or "cancelled": throw new IOException("Nabrah transcription job did not complete successfully.");
                    case "queued" or "in_progress": break;
                    default: throw new JsonException("Nabrah returned an unknown transcription job status.");
                }
                await Task.Delay(TimeSpan.FromSeconds(2), token);
                job = await ReadJobAsync(HttpMethod.Get, $"api/ext/stt/jobs/{jobId}");
                if (String(job.Body, "id") is { } returnedId && returnedId != jobId)
                    throw new JsonException("Nabrah returned an unexpected transcription job ID.");
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException("The Nabrah transcription job timed out.");
        }

        async Task<(JsonElement Body, Dictionary<string, string> Headers)> ReadJobAsync(HttpMethod method, string path, HttpContent? content = null)
        {
            using var outbound = Request(method, path, key, headers, content);
            using var response = await NativeHttp.SendAsync(client, outbound, token);
            return (await NativeHttp.ReadAsync<JsonElement>(response, Json, token), NativeHttp.SafeResponseMetadataHeaders(response));
        }
    }

    private static HttpRequestMessage Request(HttpMethod method, string path, string key, IReadOnlyDictionary<string, string> headers, HttpContent? content)
    {
        var request = new HttpRequestMessage(method, path) { Content = content };
        request.Headers.Add("X-API-Key", key);
        NativeHttp.ApplyHeaders(request, headers);
        return request;
    }

    private static Dictionary<string, JsonElement> Options(IReadOnlyDictionary<string, JsonElement>? options, IReadOnlySet<string> controls)
    {
        var payload = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var name in new[] { "providerMetadata", "providerOptions" })
        {
            if (options?.TryGetValue(name, out var envelope) != true) continue;
            if (envelope.ValueKind != JsonValueKind.Object) throw new ProviderRequestException($"{name} must be an object.");
            if (envelope.TryGetProperty(Id, out var scoped))
                foreach (var (field, value) in NativeMediaOptions.Read(Id, new Dictionary<string, JsonElement> { [Id] = scoped }, controls))
                    payload[field] = value;
        }
        foreach (var (field, value) in NativeMediaOptions.Read(Id, options, controls)) payload[field] = value;
        return payload;
    }

    private static void AddField(MultipartFormDataContent form, string name, JsonElement value)
        => form.Add(new StringContent(value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? "", JsonValueKind.Null => "", _ => value.GetRawText()
        }), name);
}
