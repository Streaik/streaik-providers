using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class DeepScriptRegistration
{
    public static IServiceCollection AddDeepScript(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, DeepScriptProvider.Id, "https://api.deepscript.com/v1/");
        return services.AddProvider<DeepScriptProvider>(DeepScriptProvider.Id);
    }
}

internal sealed class DeepScriptProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, ITranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "deepscript";
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase) { "file", "model" };

    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct)
        => StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct);

    public bool IsSpeechModel(string model) => false;
    public bool IsTranscriptionModel(string model) => model is "standard" or "premium" or "premium_jade";

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Unknown DeepScript transcription model.");
        var fields = NativeMediaOptions.Read(Id, options, Reserved);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var form = new MultipartFormDataContent();
        AddFile(form, "file", audio, mediaType, fileName);
        form.Add(new StringContent(model), "model");
        form.Add(new StringContent(NativeMediaOptions.StringOption(fields, "language") ?? language ?? "auto"), "language");
        foreach (var name in new[] { "vocabulary", "vocabulary_id", "num_speakers", "min_speakers", "max_speakers" })
            if (fields.TryGetValue(name, out var value) && value.ValueKind != JsonValueKind.Null)
                form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);

        var upload = await Send(HttpMethod.Post, "transcriptions", form, ct);
        if (!Guid.TryParseExact(String(upload.Data, "id"), "D", out var id)) throw new JsonException("Invalid DeepScript transcription ID.");
        var path = $"transcriptions/{id:D}";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        try
        {
            while (true)
            {
                var status = await Send(HttpMethod.Get, path + "/status", null, deadline.Token);
                var state = String(status.Data, "status");
                if (state is "queued" or "processing")
                {
                    await Task.Delay(TimeSpan.FromSeconds(3), deadline.Token);
                    continue;
                }
                if (state is not ("completed" or "failed")) throw new JsonException("Invalid DeepScript transcription status.");
                // Both terminal states require detail: the lightweight status omits errorMessage.
                var (data, responseHeaders) = await Send(HttpMethod.Get, path, null, deadline.Token);
                if (state == "failed" || String(data, "status") == "failed")
                    throw new ProviderRequestException(ProviderErrorText.Sanitize(String(data, "errorMessage"), [key]) ?? "DeepScript transcription failed.", 502);
                var body = NativeMediaOptions.SafeResult(data, key);
                var words = HttpFileTranscription.Timings(Property(body, "resultJson"), "words", "word").ToArray();
                return new()
                {
                    Text = String(body, "resultText") ?? throw new JsonException("Missing DeepScript transcript."),
                    Language = String(body, "detectedLanguage") ?? String(body, "language"),
                    Words = words.Length == 0 ? null : words,
                    DurationInSeconds = HttpFileTranscription.Number(body, "duration"),
                    Usage = UsageCounts(body, "duration", "wordCount", "speakerCount"),
                    ProviderMetadata = HttpFileTranscription.Metadata(Id, body, responseHeaders),
                    Response = new() { ModelId = model, Timestamp = DateTime.UtcNow, Headers = responseHeaders, Body = body }
                };
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new ProviderRequestException("DeepScript transcription timed out.", 504);
        }

        async Task<(JsonElement Data, Dictionary<string, string> Headers)> Send(HttpMethod method, string route, HttpContent? content, CancellationToken token)
        {
            using var request = new HttpRequestMessage(method, route) { Content = content };
            request.Headers.Authorization = new("Bearer", key);
            NativeHttp.ApplyHeaders(request, headers);
            using var response = await NativeHttp.SendAsync(client, request, token,
                problem => String(problem, "detail"), problem => String(problem, "type")?.Split('/').Last());
            var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, token);
            return (Property(raw, "data"), NativeHttp.SafeResponseMetadataHeaders(response));
        }
    }
}
