using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class VatisTechRegistration
{
    public static IServiceCollection AddVatisTech(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, VatisTechProvider.Id, "https://api.eu.vatis.tech/v1/");
        return services.AddProvider<VatisTechProvider>(VatisTechProvider.Id);
    }
}

internal sealed class VatisTechProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, ITranscriptionProvider, IStreamingTranscriptionProvider, IChatAudioRoutingProvider, IRealtimeTokenProvider
{
    internal const string Id = "vatistech";
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
        { "file", "url", "model", "model_id", "token", "stream", "response_format", "timestamp_granularities", "timestamp_granularities[]",
          "store", "improve_model", "webhook", "webhook_id", "async", "id", "transcript_id", "endpoint" };

    private static bool Live(string model) => model.StartsWith("vatis_", StringComparison.Ordinal) && model.EndsWith("_realtime", StringComparison.Ordinal)
        && NativeVideoMedia.ValidId(model);
    public bool IsSpeechModel(string model) => false;
    public bool IsTranscriptionModel(string model) => NativeVideoMedia.ValidId(model) && !Live(model);

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var key = credentials.GetApiKey(Id);
        if (string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var data = await NativeHttp.GetAsync<JsonElement>(client, "models", NativeHttp.Bearer(key), ct);
        var seen = new HashSet<string>();
        foreach (var row in Array(Property(data, "models")))
        {
            var mode = String(row, "mode");
            if (mode is not ("batch" or "realtime") || Property(row, "licensed").ValueKind == JsonValueKind.False
                || String(row, "id") is not { } model || !NativeVideoMedia.ValidId(model) || !seen.Add(model)) continue;
            yield return new() { Id = model, Type = "transcription", OwnedBy = Id, Name = String(row, "name") ?? model,
                Description = string.Join(", ", Array(Property(row, "languages")).Select(x => x.ToString())), Tags = mode == "realtime" ? ["realtime"] : null };
        }
    }

    public async Task<RealtimeTokenResponse> CreateRealtimeTokenAsync(string model, RealtimeTokenRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        RealtimeOptions.ValidateNativeConfig(request.SessionConfig);
        if (!Live(model) || RealtimeOptions.Read(request, Id).Count != 0) throw new ProviderRequestException("Select a Vatis realtime model and configure the socket on the client.");
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var message = new HttpRequestMessage(HttpMethod.Post, "tokens") { Content = JsonContent.Create(new { type = "realtime" }) };
        message.Headers.Authorization = new("Bearer", key);
        using var response = await NativeHttp.SendAsync(client, message, ct, errorText: _ => "Vatis token request failed.");
        var result = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var token = RealtimeOptions.Required(result, "token", key);
        if (String(result, "type") != "realtime" || !token.StartsWith("vatis_tk_", StringComparison.Ordinal) || token.Length is <= 9 or > 4096
            || token.Contains(key, StringComparison.Ordinal) || token.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '~' or '.'))
            || RealtimeOptions.ReadDate(String(result, "expires_at")) is not { } expiry || expiry <= DateTimeOffset.UtcNow)
            throw new JsonException("Invalid Vatis token response.");
        return new() { Token = token, ExpiresAt = expiry.ToUnixTimeSeconds(), Url = $"wss://api.eu.vatis.tech/v1/speech-to-text/realtime?model_id={Uri.EscapeDataString(model)}" };
    }

    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct) => HttpFileTranscription.StreamAsync(this, request, headers, ct);

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Select a Vatis batch model.");
        var key = RequiredKey(credentials, Id);
        var fields = ToObject(NativeMediaOptions.Read(Id, options, Reserved));
        language ??= fields["language"]?.ToString();
        fields.Remove("language");
        if (!string.IsNullOrWhiteSpace(language)) fields["language_code"] = language;
        fields["model_id"] = model;
        fields["improve_model"] = false;
        fields["timestamps"] ??= "word";
        using var form = new MultipartFormDataContent();
        AddFile(form, "file", audio, mediaType, fileName);
        AddFields(form, fields);
        using var client = clients.CreateClient(Id);
        // Never replay a caller's idempotency key: the returned transcript might predate this request.
        using var upload = new HttpRequestMessage(HttpMethod.Post, "speech-to-text") { Content = form };
        upload.Headers.Authorization = new("Bearer", key);
        using var accepted = await NativeHttp.SendAsync(client, upload, ct);
        var job = await NativeHttp.ReadAsync<JsonElement>(accepted, Json, ct);
        if (accepted.StatusCode != HttpStatusCode.Accepted || String(job, "status") != "queued" || String(job, "id") is not { Length: > 3 } id
            || !id.StartsWith("tr_", StringComparison.Ordinal) || !NativeVideoMedia.ValidId(id)) throw new JsonException("Invalid Vatis job.");
        var path = "transcripts/" + Uri.EscapeDataString(id);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        TranscriptionResponse? result = null;
        try
        {
            for (var attempt = 0; attempt < 300; attempt++)
            {
                using var poll = new HttpRequestMessage(HttpMethod.Get, path);
                poll.Headers.Authorization = new("Bearer", key);
                using var response = await client.SendAsync(poll, deadline.Token);
                if (response.StatusCode != HttpStatusCode.ServiceUnavailable)
                {
                    await NativeHttp.EnsureSuccessAsync(response, poll, client.DefaultRequestHeaders, deadline.Token);
                    var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, deadline.Token);
                    if (String(body, "id") != id) throw new JsonException("Vatis transcript ID mismatch.");
                    switch (String(body, "status"))
                    {
                        case "completed":
                            result = HttpFileTranscription.TimedTranscript(body, Id, model, key, "duration_s", response);
                            return result;
                        case "failed": throw new ProviderRequestException("Vatis transcription failed.", 502);
                        case "queued": case "processing": break;
                        default: throw new JsonException("Unexpected Vatis transcript status.");
                    }
                }
                var delay = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(2);
                if (delay > TimeSpan.FromMinutes(10)) break;
                await Task.Delay(delay, deadline.Token);
            }
            throw new ProviderRequestException("Vatis transcription timed out.", 504);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new ProviderRequestException("Vatis transcription timed out.", 504); }
        finally
        {
            // Stop even a cancelled job. Cleanup cannot replace an already captured result or mask a failure.
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            try
            {
                using var delete = new HttpRequestMessage(HttpMethod.Delete, path);
                delete.Headers.Authorization = new("Bearer", key);
                using var deleted = await client.SendAsync(delete, cleanup.Token);
                if (deleted.StatusCode != HttpStatusCode.NotFound) deleted.EnsureSuccessStatusCode();
            }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException or IOException)
            {
                if (result != null) result.Warnings = [new { type = "other", message = "Vatis transcript deletion could not be confirmed." }];
            }
        }
    }
}
