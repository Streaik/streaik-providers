using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Core.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class VocalStackProviderRegistration
{
    public static IServiceCollection AddVocalStack(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, VocalStackProvider.Id, "https://api.vocalstack.com/v1/");
        return services.AddProvider<VocalStackProvider>(VocalStackProvider.Id);
    }
}

internal sealed class VocalStackProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : ITranscriptionProvider, INativeAudioTranscriptionProvider
{
    internal const string Id = "vocalstack";
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
        { "model", "file", "audio", "stream", "response_format", "language" };

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var native = NativeMediaOptions.Read(Id, options, Reserved);
        var settings = ToObject(native);
        if (!string.IsNullOrWhiteSpace(language))
        {
            if (settings["settings"] is null) settings["settings"] = new JsonObject();
            if (settings["settings"] is not JsonObject languageSettings)
                throw new ProviderRequestException("VocalStack settings must be an object.");
            languageSettings.TryAdd("spokenLanguage", language);
        }

        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        var token = deadline.Token;
        var started = DateTime.UtcNow;
        try
        {
            using var form = new MultipartFormDataContent();
            AddFile(form, "file", audio, mediaType, fileName);
            if (settings.Count > 0) form.Add(JsonContent.Create(settings, options: Json), "options");
            using var create = new HttpRequestMessage(HttpMethod.Post, "transcriptions") { Content = form };
            create.Headers.Authorization = new("Bearer", key);
            create.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            NativeHttp.ApplyHeaders(create, headers);
            using var submitted = await NativeHttp.SendAsync(client, create, token);
            var submission = await NativeHttp.ReadAsync<JsonElement>(submitted, Json, token);
            var recordingId = String(Property(submission, "job"), "recordingId");
            if (string.IsNullOrWhiteSpace(recordingId) || recordingId is "." or ".." || recordingId.Any(char.IsControl))
                throw new JsonException("VocalStack did not return a valid recording ID.");

            var path = $"recordings/{Uri.EscapeDataString(recordingId)}";
            JsonElement job;
            while (true)
            {
                job = await JsonAsync<JsonElement>(client, HttpMethod.Get, $"{path}/job", null, "Bearer", key, headers, token);
                var state = String(job, "state")?.ToLowerInvariant() ?? throw new JsonException("VocalStack did not return a job state.");
                if (state == "done") break;
                if (state is "failed" or "cancelled" or "canceled")
                    throw new IOException(ProviderErrorText.Sanitize(String(job, "error") ?? String(job, "errorCode"), [key])
                        ?? $"VocalStack transcription job {state}.");
                await Task.Delay(TimeSpan.FromSeconds(2), token);
            }

            var transcript = await JsonAsync<JsonElement>(client, HttpMethod.Get, $"{path}/transcript", null, "Bearer", key, headers, token);
            var segments = new List<TranscriptionSegment>();
            foreach (var sentence in Array(Property(transcript, "sentences")))
                if (String(sentence, "text") is { } text && !string.IsNullOrWhiteSpace(text))
                {
                    var start = Number(sentence, "start") ?? 0;
                    segments.Add(new() { Text = text, StartSecond = start, EndSecond = Number(sentence, "end") ?? start });
                }

            var fullText = String(transcript, "text");
            var rawTranscript = NativeMediaOptions.SafeResult(transcript, key);
            return new()
            {
                Text = string.IsNullOrWhiteSpace(fullText) ? string.Join(' ', segments.Select(segment => segment.Text)) : fullText,
                Language = String(transcript, "spokenLanguage") ?? String(transcript, "language"),
                DurationInSeconds = Number(transcript, "duration"), Segments = segments,
                ProviderMetadata = NativeMediaOptions.Metadata(Id, new { recordingId,
                    submission = NativeMediaOptions.SafeResult(submission, key), job = NativeMediaOptions.SafeResult(job, key), transcript = rawTranscript }),
                Request = settings.Count == 0 ? null : new() { Body = settings.ToJsonString(Json) },
                Response = new() { Timestamp = started, ModelId = model, Body = rawTranscript }
            };
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new ProviderRequestException("VocalStack transcription timed out.", 504);
        }
    }

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var format = request["response_format"].ToString().Trim().ToLowerInvariant();
        var stream = string.Equals(request["stream"], "true", StringComparison.OrdinalIgnoreCase);
        if (format is not ("" or "json" or "text" or "verbose_json") || stream && format is not ("" or "json"))
            throw new ProviderRequestException("Unsupported VocalStack transcription response format.");
        if (request.Files.GetFile("file") is not { Length: > 0 } file) throw new ProviderRequestException("An audio file is required.");

        var options = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        try
        {
            foreach (var field in new[] { "options", Id, "providerOptions" })
                if (request.TryGetValue(field, out var raw))
                    options[field == "options" ? Id : field] = JsonSerializer.Deserialize<JsonElement>(raw.ToString());
        }
        catch (JsonException) { throw new ProviderRequestException("VocalStack options must be valid JSON."); }

        await using var audio = file.OpenReadStream();
        var transcript = await TranscribeAsync(model, audio, file.ContentType, file.FileName, request["language"], options, headers, ct);
        HttpContent content;
        if (stream)
        {
            // The upstream is batch-only; emit the finished transcript on the existing OpenAI SSE surface.
            var delta = transcript.Text.Length == 0 ? "" : Frame(new OpenAITranscriptionTextDelta { Delta = transcript.Text });
            content = new StringContent(delta + Frame(new OpenAITranscriptionTextDone { Text = transcript.Text }), Encoding.UTF8, "text/event-stream");
        }
        else content = format switch
        {
            "text" => new StringContent(transcript.Text, Encoding.UTF8, "text/plain"),
            "verbose_json" => JsonContent.Create(new OpenAITranscriptionVerboseResponse
            {
                Text = transcript.Text, Language = transcript.Language ?? "", Duration = transcript.DurationInSeconds ?? 0,
                Segments = transcript.Segments.Select((segment, index) => new OpenAITranscriptionSegment
                {
                    Id = index, Seek = 0, Start = segment.StartSecond, End = segment.EndSecond, Text = segment.Text,
                    Tokens = [], Temperature = 0, AverageLogprob = 0, CompressionRatio = 0, NoSpeechProbability = 0
                }).ToArray(),
                Words = []
            }, options: Json),
            _ => JsonContent.Create(new OpenAITranscriptionResponse { Text = transcript.Text }, options: Json)
        };
        return new(HttpStatusCode.OK) { Content = content };
    }

    private static string Frame<T>(T value) => $"data: {JsonSerializer.Serialize(value, Json)}\n\n";
    private static double? Number(JsonElement item, string name)
        => Property(item, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out var number) ? number : null;
}
