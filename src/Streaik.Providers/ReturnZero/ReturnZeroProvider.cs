using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class ReturnZeroRegistration
{
    public static IServiceCollection AddReturnZero(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ReturnZeroProvider.Id, "https://openapi.vito.ai/v1/");
        return services.AddProvider<ReturnZeroProvider>(ReturnZeroProvider.Id);
    }
}

internal sealed class ReturnZeroProvider(IHttpClientFactory clients, IProviderCredentials credentials, TimeProvider? time = null)
    : IModelListingProvider, ITranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "returnzero";
    private readonly TimeProvider clock = time ?? TimeProvider.System;
    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct) => StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct);
    public bool IsSpeechModel(string model) => false;
    public bool IsTranscriptionModel(string model) => model is "sommers" or "whisper";

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Unknown ReturnZero model.");
        var config = NativeMediaOptions.Read(Id, options, new HashSet<string> { "file", "model", "model_name", "response_format", "stream",
            "timestamp_granularities", "timestamp_granularities[]", "temperature", "prompt", "client_secret", "client_id", "access_token" }, legacyMetadata: true);
        NativeMediaOptions.Set(config, "model_name", model);
        if (string.IsNullOrWhiteSpace(language)) language = NativeMediaOptions.StringOption(config, "language");
        if (language == "auto") language = model == "whisper" ? "detect" : null;
        if (string.IsNullOrWhiteSpace(language))
        {
            if (model == "whisper") throw new ProviderRequestException("ReturnZero Whisper requires a language, detect or multi.");
            config.Remove("language");
        }
        else NativeMediaOptions.Set(config, "language", language);

        var pair = RequiredKey(credentials, Id).Split(':', 2);
        if (pair.Length != 2 || pair.Any(string.IsNullOrWhiteSpace)) throw new ProviderRequestException("ReturnZero requires client_id:client_secret.");
        using var client = clients.CreateClient(Id);
        async Task<(string Token, long Expiry)> Authenticate(CancellationToken cancellation)
        {
            using var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["client_id"] = pair[0], ["client_secret"] = pair[1] });
            using var response = await client.PostAsync("authenticate", form, cancellation);
            if (!response.IsSuccessStatusCode) throw new ProviderRequestException("ReturnZero authentication failed.", (int)response.StatusCode);
            var result = await NativeHttp.ReadAsync<JsonElement>(response, Json, cancellation);
            if (String(result, "access_token") is not { Length: > 0 } jwt || Property(result, "expire_at") is not { ValueKind: JsonValueKind.Number } expiry
                || !expiry.TryGetInt64(out var until) || until <= clock.GetUtcNow().ToUnixTimeSeconds()) throw new JsonException("Invalid ReturnZero credential response.");
            return (jwt, until);
        }

        var auth = await Authenticate(ct);
        using var upload = new MultipartFormDataContent();
        upload.Add(new StringContent(JsonSerializer.Serialize(config, Json)), "config");
        AddFile(upload, "file", audio, mediaType, fileName);
        using var accepted = await SendAsync(client, HttpMethod.Post, "transcribe", upload, "Bearer", auth.Token, MediaJob.EmptyHeaders, ct);
        var id = MediaJob.JobId(await NativeHttp.ReadAsync<JsonElement>(accepted, Json, ct));
        using var deadline = new CancellationTokenSource(TimeSpan.FromHours(5), clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var token = linked.Token;
        var delay = MediaJob.PollSeconds(accepted, 0);
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(delay, 18000)), clock, token);
                if (auth.Expiry <= clock.GetUtcNow().AddMinutes(1).ToUnixTimeSeconds()) auth = await Authenticate(token);
                using var get = new HttpRequestMessage(HttpMethod.Get, "transcribe/" + id);
                get.Headers.Authorization = new("Bearer", auth.Token);
                using var result = await client.SendAsync(get, HttpCompletionOption.ResponseHeadersRead, token);
                delay = MediaJob.PollSeconds(result, 5);
                if (result.StatusCode == HttpStatusCode.TooManyRequests) continue;
                await NativeHttp.EnsureSuccessAsync(result, get, client.DefaultRequestHeaders, token);
                var body = NativeMediaOptions.SafeResult(await NativeHttp.ReadAsync<JsonElement>(result, Json, token), auth.Token);
                body = NativeMediaOptions.SafeResult(body, pair[1]);
                if (String(body, "id") != id) throw new JsonException("ReturnZero job ID mismatch.");
                switch (String(body, "status"))
                {
                    case "transcribing": continue;
                    case "failed":
                        var error = Property(body, "error");
                        throw new UpstreamHttpException(HttpStatusCode.BadGateway, String(error, "message") ?? "ReturnZero job failed.") { NativeCode = String(error, "code") };
                    case "completed": break;
                    default: throw new JsonException("Unknown ReturnZero job status.");
                }
                var rows = Property(Property(body, "results"), "utterances");
                if (rows.ValueKind != JsonValueKind.Array) throw new JsonException("Missing ReturnZero utterances.");
                var segments = new List<TranscriptionSegment>();
                var languages = new HashSet<string>();
                foreach (var row in rows.EnumerateArray())
                {
                    if (String(row, "lang") is { Length: > 0 } lang) languages.Add(lang);
                    var start = HttpFileTranscription.Number(row, "start_at") ?? throw new JsonException("Missing start_at.");
                    var duration = HttpFileTranscription.Number(row, "duration") ?? throw new JsonException("Missing duration.");
                    segments.Add(new() { Text = String(row, "msg") ?? throw new JsonException("Missing utterance text."),
                        StartSecond = start / 1000, EndSecond = (start + duration) / 1000 });
                }
                return new() { Text = string.Join(' ', segments.Select(s => s.Text)), Segments = segments,
                    Language = languages.Count == 1 ? languages.Single() : null, ProviderMetadata = NativeMediaOptions.Metadata(Id, body),
                    Response = new() { ModelId = model, Body = body, Timestamp = clock.GetUtcNow().UtcDateTime, Headers = NativeHttp.SafeResponseMetadataHeaders(result) } };
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new ProviderRequestException("ReturnZero transcription timed out.", 504);
        }
    }
}
