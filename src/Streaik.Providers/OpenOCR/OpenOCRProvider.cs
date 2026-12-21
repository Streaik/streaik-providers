using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.OpenOCR;

public static class OpenOCRProviderRegistration
{
    public static IServiceCollection AddOpenOCR(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, OpenOCRProvider.Id, "https://api.open-ocr.com/v1/");
        return services.AddProvider<OpenOCRProvider>(OpenOCRProvider.Id, "Idempotency-Key", "X-OpenOCR-Require-Engine", "X-OpenOCR-Keepalive");
    }
}

internal sealed class OpenOCRProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IChatCompletionsProvider, INativeChatOptionsProvider
{
    internal const string Id = "openocr";
    private const string Idempotency = "Idempotency-Key";

    public bool UsesScopedChatOptions => true;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        var catalog = await NativeHttp.GetAsync<JsonElement>(client, "engines", static _ => { }, ct);
        if (Property(catalog, "data") is not { ValueKind: JsonValueKind.Array } engines)
            throw new JsonException("OpenOCR did not return its engine catalog.");
        foreach (var engine in engines.EnumerateArray())
            if (String(engine, "status") == "available" && Property(engine, "batch_only").ValueKind != JsonValueKind.True
                && String(engine, "id") is { Length: > 0 } id)
                yield return new() { Id = id, Name = String(engine, "name") ?? id, Type = "language", OwnedBy = String(engine, "provider") ?? Id };
    }

    public async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        NativeTextTask.Validate(request);
        var files = NativeDocumentChat.Read(request, allowUrl: true, providerValidatesUrl: true);
        var options = NativeDocumentChat.Options(request, Id, ["engine", "idempotency_key", Idempotency, "X-OpenOCR-Require-Engine", "X-OpenOCR-Keepalive"]);
        Set(options, "engine", request.Model);

        var submittedHeaders = new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase);
        submittedHeaders.Remove(Idempotency, out var idempotencyKey);
        if (idempotencyKey is not null && (files.Length != 1 || !Guid.TryParseExact(idempotencyKey, "D", out _)))
            throw new ProviderRequestException("OpenOCR Idempotency-Key must be a UUID and identify a single document submission.", 422);

        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var results = new List<object>();
        var texts = new List<string>();
        foreach (var file in files)
        {
            // Only OpenOCR fetches linked documents. Never retrieve caller URLs in the gateway.
            if (file.Url is { } url) Set(options, "input", new { type = "url", url });
            else Set(options, "input", new { type = "base64", data_base64 = file.Base64, mime_type = file.MediaType });
            submittedHeaders[Idempotency] = idempotencyKey ?? Guid.NewGuid().ToString();
            var result = await RecognizeAsync(client, options, submittedHeaders, key, file.Url, ct);
            var safe = SafeResult(result.Body, key, file.Url);
            texts.Add(String(safe, "extracted_text") ?? "");
            results.Add(new { file.Filename, file.MediaType, response = safe,
                submission = result.Submission is { } submission ? SafeResult(submission, key, file.Url) : (JsonElement?)null,
                headers = SafeResult(JsonSerializer.SerializeToElement(result.Headers, Json), key, file.Url) });
        }
        return NativeTextTask.Result(request.Model, Id, string.Join("\n\n", texts), new { files = results });
    }

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        yield return NativeTextTask.Completed(await CompleteChatAsync(request, headers, ct));
    }

    private static async Task<(JsonElement Body, JsonElement? Submission, Dictionary<string, string> Headers)> RecognizeAsync(HttpClient client,
        Dictionary<string, JsonElement> options, Dictionary<string, string> headers, string key, string? documentUrl, CancellationToken ct)
    {
        var auth = NativeHttp.Bearer(key);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromMinutes(5));
        var token = budget.Token;
        try
        {
            JsonElement raw;
            Dictionary<string, string> responseHeaders;
            using (var submit = NativeHttp.Post("ocr", options, auth, headers, Json, "application/json, text/plain, text/markdown"))
            using (var response = await NativeHttp.SendAsync(client, submit, token, ErrorText))
            {
                responseHeaders = NativeHttp.SafeResponseMetadataHeaders(response);
                foreach (var name in new[] { "x-ocr-engine", "x-ocr-warning", "x-ocr-warnings", "x-ocr-pages", "x-ocr-pages-total",
                    "x-ocr-attempts-complete", "x-ocr-rotated-pages", "x-cost-debited", "x-remaining-balance", "x-openocr-keepalive" })
                    if (response.Headers.TryGetValues(name, out var values)) responseHeaders[name] = string.Join(", ", values);
                if (response.StatusCode == HttpStatusCode.OK && response.Content.Headers.ContentType?.MediaType is "text/plain" or "text/markdown")
                {
                    raw = JsonSerializer.SerializeToElement(new { extracted_text = await response.Content.ReadAsStringAsync(token) }, Json);
                    return (raw, null, responseHeaders);
                }
                raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, token);
            }

            // HTTP 202 can be either an early-flushed final result or a real pending job.
            JsonElement? submission = null;
            if (Pending(raw))
            {
                submission = raw;
                raw = await PollAsync(client, raw, auth, token);
            }
            if (String(raw, "status") is "succeeded" or "partial") return (raw, submission, responseHeaders);
            if (String(raw, "status") is null) throw new JsonException("OpenOCR did not return an OCR status.");
            var safe = SafeResult(raw, key, documentUrl);
            var diagnostic = ProviderErrorText.Sanitize(ErrorText(safe), [key]) ?? "OpenOCR did not complete successfully.";
            var upstreamStatus = Property(raw, "http_status");
            var code = upstreamStatus.ValueKind == JsonValueKind.Number && upstreamStatus.TryGetInt32(out var number) && number is >= 400 and <= 599
                ? (HttpStatusCode)number : HttpStatusCode.ServiceUnavailable;
            var retry = Property(raw, "retry_after_seconds");
            throw new UpstreamHttpException(code, diagnostic)
            {
                RetryAfter = retry.ValueKind == JsonValueKind.Number && retry.TryGetInt32(out var seconds) && seconds >= 0
                    ? seconds.ToString(CultureInfo.InvariantCulture) : null
            };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && budget.IsCancellationRequested)
        {
            throw new TimeoutException("OpenOCR did not finish within the request budget.");
        }
    }

    private static bool Pending(JsonElement result) => String(result, "status") is "queued" or "processing";

    private static async Task<JsonElement> PollAsync(HttpClient client, JsonElement accepted, Action<HttpRequestHeaders> auth, CancellationToken ct)
    {
        var path = PollPath(client.BaseAddress!, accepted);
        var result = await NativeHttp.GetAsync<JsonElement>(client, path, auth, ct);
        while (true)
        {
            if (path.EndsWith("/status", StringComparison.Ordinal) && String(result, "status") == "succeeded")
            {
                path = path[..^"status".Length] + "result";
                result = await NativeHttp.GetAsync<JsonElement>(client, path, auth, ct);
            }
            if (!Pending(result) && !(path.EndsWith("/result", StringComparison.Ordinal)
                && String(Property(result, "error"), "code") == "processing")) return result;
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
            result = await NativeHttp.GetAsync<JsonElement>(client, path, auth, ct);
        }
    }

    private static string PollPath(Uri origin, JsonElement accepted)
    {
        if (String(accepted, "poll_url") is not { } poll)
        {
            if (String(accepted, "request_id") is { } id && IsPathId(id)) return $"ocr/{id}";
            throw new IOException("OpenOCR accepted the request without a valid status reference.");
        }
        if (Uri.TryCreate(origin, poll, out var uri) && uri.Scheme == origin.Scheme && uri.IdnHost == origin.IdnHost && uri.Port == origin.Port
            && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0)
        {
            var parts = uri.AbsolutePath.Split('/');
            if (parts is ["", "v1", "ocr", var request] && IsPathId(request) && request != "batch"
                || parts is ["", "v1", "ocr", "jobs", var job, "status" or "result"] && IsPathId(job))
                return uri.AbsolutePath;
        }
        throw new IOException("OpenOCR returned an invalid OCR polling URL.");
    }

    private static bool IsPathId(string value) => value.Length is > 0 and <= 200 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static string? ErrorText(JsonElement raw) => ProviderErrorText.FromJson(raw) ?? String(raw, "provider_error") ?? String(raw, "error");
}
