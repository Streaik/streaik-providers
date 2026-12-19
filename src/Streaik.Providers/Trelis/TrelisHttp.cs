using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Trelis;

// Native HTTP operations without equivalents in the public gateway protocols.
public sealed class TrelisHttp(IHttpClientFactory clients, IProviderCredentials credentials)
{
    public const string Id = "trelis";

    public Task<JsonElement> GetPricingAsync(CancellationToken ct) => PublicAsync("v1/pricing", ct);

    public Task<JsonElement> ListVoicesAsync(string? model, CancellationToken ct)
        => PublicAsync("v1/audio/voices" + (model is null ? "" : "?model=" + Uri.EscapeDataString(model)), ct);

    public Task<HttpResponseMessage> SeparateAsync(string model, IFormCollection request, CancellationToken ct)
        => PostFormAsync("v1/audio/separate", model, request, ct);

    public Task<JsonElement> CreateUploadAsync(JsonElement request, CancellationToken ct) => PostJsonAsync("v1/uploads", request, ct);
    public Task<JsonElement> GetUploadAsync(string uploadId, CancellationToken ct) => JsonAsync(HttpMethod.Get, "v1/uploads/" + Segment(uploadId), null, ct);

    public Task<JsonElement> ListJobsAsync(string? status, string? service, int limit, int offset, CancellationToken ct)
    {
        var path = FormattableString.Invariant($"v1/jobs?limit={limit}&offset={offset}");
        if (status is not null) path += "&status=" + Uri.EscapeDataString(status);
        if (service is not null) path += "&service=" + Uri.EscapeDataString(service);
        return JsonAsync(HttpMethod.Get, path, null, ct);
    }

    public Task<JsonElement> GetJobAsync(string jobId, CancellationToken ct) => JsonAsync(HttpMethod.Get, JobPath(jobId), null, ct);
    public Task<JsonElement> DeleteJobAsync(string jobId, CancellationToken ct) => JsonAsync(HttpMethod.Delete, JobPath(jobId), null, ct);
    public Task<HttpResponseMessage> DownloadArtifactAsync(string jobId, string name, CancellationToken ct)
        => SendAsync(HttpMethod.Get, $"{JobPath(jobId)}/artifacts/{Segment(name)}", null, ct);

    public Task<JsonElement> EvaluateGuardActionAsync(JsonElement request, CancellationToken ct) => PostJsonAsync("v1/guard/evaluate", request, ct);

    internal async Task<HttpResponseMessage> PostFormAsync(string path, string model, IFormCollection request, CancellationToken ct)
    {
        if (request.Files.Count + (string.IsNullOrWhiteSpace(request["upload_id"]) ? 0 : 1) != 1)
            throw new ProviderRequestException("Supply exactly one of 'file' or 'upload_id'.");
        using var form = HttpSpeechMedia.NativeForm(request, model);
        return await SendAsync(HttpMethod.Post, path, form, ct);
    }

    internal async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content, CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        using var request = new HttpRequestMessage(method, path) { Content = content };
        request.Headers.Authorization = new("Bearer", RequiredKey(credentials, Id));
        try { return await NativeHttp.SendAsync(client, request, ct); }
        finally { request.Content = null; }
    }

    private async Task<JsonElement> PostJsonAsync(string path, JsonElement body, CancellationToken ct)
    {
        using var content = JsonContent.Create(body, options: Json);
        return await JsonAsync(HttpMethod.Post, path, content, ct);
    }

    private async Task<JsonElement> JsonAsync(HttpMethod method, string path, HttpContent? content, CancellationToken ct)
    {
        using var response = await SendAsync(method, path, content, ct);
        return await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
    }

    private async Task<JsonElement> PublicAsync(string path, CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        return await NativeHttp.GetAsync<JsonElement>(client, path, _ => { }, ct);
    }

    private static string JobPath(string jobId) => "v1/jobs/" + Segment(jobId);

    private static string Segment(string value)
    {
        if (value is "" or "." or ".." || value.Any(c => c is '/' or '\\' || char.IsControl(c)))
            throw new ProviderRequestException("Invalid Trelis job, upload, or artifact identifier.");
        return Uri.EscapeDataString(value);
    }
}
