using System.Net;
using System.Text.Json;
using Streaik.ChatCompletions.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.Munito;

internal sealed partial class MunitoProvider
{
    private async Task<ChatCompletion> RecognizeAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        NativeTextTask.Validate(request);
        var options = NativeDocumentChat.Options(request, Id, ["document"], "service_tier");
        var endpoint = Endpoint(options, "ocr");
        var async = options.Remove("async", out var preference) && (preference.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False or JsonValueKind.Null => false,
            _ => throw new ProviderRequestException("Munito OCR async must be a boolean.")
        });
        var metadata = new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase);
        var serviceTier = request.ServiceTier;
        if (options.Remove("service_tier", out var tier) && tier.ValueKind != JsonValueKind.Null)
        {
            if (tier.ValueKind != JsonValueKind.String)
                throw new ProviderRequestException("Munito service_tier must be priority, standard or flex.");
            serviceTier ??= tier.GetString();
        }
        serviceTier ??= metadata.GetValueOrDefault(ServiceTier);
        if (serviceTier is not null)
        {
            if (serviceTier is not ("priority" or "standard" or "flex"))
                throw new ProviderRequestException("Munito service_tier must be priority, standard or flex.");
            metadata[ServiceTier] = serviceTier;
        }
        if (!request.Model.Equals(AutoOcr, StringComparison.OrdinalIgnoreCase) && request.Model != "ocr-auto") Set(options, "model", request.Model);

        var key = ApiKey();
        using var client = CreateClient();
        var results = new List<object>();
        var markdown = new List<string>();
        foreach (var file in NativeDocumentChat.Read(request, allowUrl: true))
        {
            if (file.Url is { } url) Set(options, "document", new { type = "url", url });
            else Set(options, "document", new { type = "base64", data = file.Base64, filename = file.Filename });
            using var outbound = NativeHttp.Post(endpoint, options, Bearer(key), metadata, Json, "application/json");
            if (async) outbound.Headers.Add("Prefer", "respond-async");
            using var response = await NativeHttp.SendAsync(client, outbound, ct);
            var raw = response.StatusCode == HttpStatusCode.Accepted
                ? await PollOcrAsync(client, new Uri(endpoint), response.Headers.Location, key, ct)
                : await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
            if (raw.ValueKind != JsonValueKind.Object) throw new JsonException("Invalid Munito OCR response.");
            var safe = SafeResult(raw, key, file.Url);
            markdown.AddRange(Array(Property(safe, "pages")).Select(page => String(page, "markdown") ?? String(page, "text") ?? String(page, "content") ?? ""));
            results.Add(new { file.Filename, file.MediaType, response = safe });
        }
        return NativeTextTask.Result(request.Model, Id, string.Join("\n\n", markdown), new { files = results });
    }

    private static async Task<JsonElement> PollOcrAsync(HttpClient client, Uri endpoint, Uri? location, string key, CancellationToken ct)
    {
        if (location is null) throw new IOException("Munito accepted the OCR request without a job location.");
        var job = new Uri(endpoint, location);
        if (job.Scheme != Uri.UriSchemeHttps || job.IdnHost != endpoint.IdnHost || job.Port != endpoint.Port || job.UserInfo.Length != 0)
            throw new IOException("Munito returned an OCR job location outside the selected API origin.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        var delay = 500;
        try
        {
            while (true)
            {
                var result = await NativeHttp.GetAsync<JsonElement>(client, job.AbsoluteUri, Bearer(key), timeout.Token);
                if (result.ValueKind != JsonValueKind.Object) throw new JsonException("Invalid Munito OCR job response.");
                switch (String(result, "status"))
                {
                    case null or "completed": return result;
                    case "running" or "queued" or "pending": break;
                    default: throw new IOException("The Munito OCR job did not complete successfully.");
                }
                await Task.Delay(delay, timeout.Token);
                delay = Math.Min(5000, delay * 3 / 2);
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            // Cancel a billable pending job even if the request itself has disconnected.
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                using var delete = new HttpRequestMessage(HttpMethod.Delete, job);
                Bearer(key)(delete.Headers);
                using var _ = await NativeHttp.SendAsync(client, delete, cleanup.Token);
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException) { }
            if (ct.IsCancellationRequested) throw;
            throw new TimeoutException("The Munito OCR job timed out.");
        }
    }
}
