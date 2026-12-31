using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class CloudRakerRegistration
{
    public static IServiceCollection AddCloudRaker(this IServiceCollection services)
    {
        const string id = CloudRakerProvider.Id;
        ProviderServiceCollectionExtensions.AddClient(services, id, (sp, client) =>
        {
            var org = sp.RequestSetting(id, "Organization") ?? sp.GetRequiredService<IConfiguration>()["Providers:cloudraker:Organization"];
            if (string.IsNullOrEmpty(org) || org.Length > 63 || org[0] == '-' || org[^1] == '-'
                || org.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
                throw new ProviderRequestException("CloudRaker Organization must be a single DNS label.");
            client.BaseAddress = new Uri($"https://{org}.cloudraker.run/v2/");
        });
        PublicMediaDelivery.AddClient(services, CloudRakerProvider.Delivery);
        return services.AddProvider<CloudRakerProvider>(id, "Idempotency-Key");
    }
}

internal sealed partial class CloudRakerProvider(IHttpClientFactory clients, IProviderCredentials credentials, TimeProvider? time = null)
    : IModelListingProvider, IChatCompletionsProvider, INativeChatOptionsProvider, ITranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "cloudraker", Delivery = "cloudraker-delivery";
    private const int FileLimit = 50 * 1024 * 1024;
    private readonly TimeProvider clock = time ?? TimeProvider.System;
    internal Action<JsonElement>? NativeUsageObserver { get; set; }
    public bool UsesScopedChatOptions => true;
    public bool IsSpeechModel(string model) => false;
    public bool IsTranscriptionModel(string model) => model == "transcribe";
    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct) => StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct);

    private sealed record Input(string? Name = null, string? Mime = null, string? Base64 = null, Stream? Audio = null,
        string? Url = null, string? FileId = null, string? Processing = null, int? Part = null);
    private sealed record Completed(JsonElement Job, JsonElement Output, Dictionary<string, int> Parts);

    private static string ResourceId(JsonElement body, string prefix)
    {
        var id = String(body, "id");
        if (id is null || !id.StartsWith(prefix, StringComparison.Ordinal) || id.Length <= prefix.Length
            || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')))
            throw new JsonException("Invalid CloudRaker resource ID.");
        return id;
    }

    private async Task<JsonElement> FileAsync(HttpClient client, Input input, CancellationToken ct)
    {
        if (input.Url is { } url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.UserInfo.Length != 0)
                throw new ProviderRequestException("CloudRaker requires HTTPS file URLs.");
            return JsonSerializer.SerializeToElement(new { url, name = input.Name, processing = input.Processing }, Json);
        }
        if (input.Processing != null) throw new ProviderRequestException("Processing can only be set for URL inputs.");
        if (input.FileId is { Length: > 0 } existing) return JsonSerializer.SerializeToElement(new { id = existing });

        var name = input.Name ?? "upload";
        if (name.Length > 255) throw new ProviderRequestException("CloudRaker filenames cannot exceed 255 characters.");
        ArraySegment<byte> bytes;
        if (input.Audio != null) bytes = await BoundedBytesAsync(input.Audio, FileLimit, ct);
        else
        {
            if (input.Base64 is null) throw new ProviderRequestException("Missing CloudRaker file.");
            if (input.Base64.Length > (FileLimit + 2) / 3 * 4) throw new ProviderRequestException("File exceeds 50 MiB.", 413);
            try { bytes = Convert.FromBase64String(input.Base64); }
            catch (FormatException) { throw new ProviderRequestException("Invalid file data."); }
        }
        if (bytes.Count == 0 || bytes.Count > FileLimit) throw new ProviderRequestException("Expected a nonempty file up to 50 MiB.", 413);
        using var upload = new HttpRequestMessage(HttpMethod.Post, $"files?name={Uri.EscapeDataString(name)}")
            { Content = new ByteArrayContent(bytes.Array!, bytes.Offset, bytes.Count) };
        upload.Content.Headers.ContentLength = bytes.Count;
        upload.Content.Headers.ContentType = MediaTypeHeaderValue.TryParse(input.Mime, out var mime) ? mime : new("application/octet-stream");
        var file = await SendAsync(client, upload, ct);
        var id = ResourceId(file, "file_");
        for (var poll = 0; String(file, "status") is "uploading" or "processing"; poll++)
        {
            if (poll >= 60) throw new ProviderRequestException("CloudRaker file readiness timed out.", 504);
            await Task.Delay(TimeSpan.FromSeconds(1), clock, ct);
            using var get = new HttpRequestMessage(HttpMethod.Get, $"files/{id}");
            file = await SendAsync(client, get, ct);
            if (ResourceId(file, "file_") != id) throw new JsonException("CloudRaker file ID changed.");
        }
        if (String(file, "status") != "ready") throw new ProviderRequestException("CloudRaker file was not ready.", 502);
        return JsonSerializer.SerializeToElement(new { id, ephemeral = true });
    }

    private static async Task<JsonElement> SendAsync(HttpClient client, HttpRequestMessage request, CancellationToken ct)
    {
        using var response = await NativeHttp.SendAsync(client, request, ct);
        return await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
    }

    private async Task<Completed> RunAsync(string capability, Input[] inputs, Dictionary<string, JsonElement> body,
        IReadOnlyDictionary<string, string> headers, CancellationToken cancellation)
    {
        if (inputs.Length is < 1 or > 100 || capability != "extract" && inputs.Length != 1)
            throw new ProviderRequestException("Expected one input, or up to 100 for extraction.");
        var key = headers.GetValueOrDefault("Idempotency-Key") ?? Guid.NewGuid().ToString("D");
        if (string.IsNullOrWhiteSpace(key) || key.Length > 255 || key.Any(c => c < ' ' || c > '~'))
            throw new ProviderRequestException("Invalid CloudRaker Idempotency-Key.");
        using var client = clients.CreateClient(Id);
        NativeHttp.Bearer(RequiredKey(credentials, Id))(client.DefaultRequestHeaders);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(10), clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, deadline.Token);
        var ct = linked.Token;
        string? active = null;
        try
        {
            var files = new List<JsonElement>();
            var parts = new Dictionary<string, int>();
            foreach (var input in inputs)
            {
                var file = await FileAsync(client, input, ct);
                files.Add(file);
                if (input.Part is int part && String(file, "id") is { } id && !parts.TryAdd(id, part)) parts[id] = -1;
            }
            if (files.Count == 1) body["file"] = files[0];
            else body["files"] = JsonSerializer.SerializeToElement(files);
            // A new upload would change the job body. Never restart submission while polling.
            using var submit = new HttpRequestMessage(HttpMethod.Post, capability) { Content = JsonContent.Create(body, options: Json) };
            submit.Headers.Add("Idempotency-Key", key);
            submit.Headers.Add("Prefer", "respond-async");
            var job = await SendAsync(client, submit, ct);
            for (var poll = 0; ; poll++)
            {
                var status = String(job, "status");
                if (active != null && String(job, "id") is { } returned && returned != active) throw new JsonException("CloudRaker job ID changed.");
                if (status is "succeeded" or "failed" or "expired" or "cancelled" && NativeUsage(job) is { } usage)
                    NativeUsageObserver?.Invoke(usage);
                switch (status)
                {
                    case "succeeded":
                        active = null;
                        var output = Property(Property(job, "output"), "output");
                        if (output.ValueKind != JsonValueKind.Object) throw new JsonException("Missing CloudRaker output.");
                        return new(job, output, parts);
                    case "failed": case "expired": case "cancelled":
                        active = null;
                        throw new ProviderRequestException($"CloudRaker job {status}: {String(Property(job, "error"), "code")}", 502);
                    case "queued": case "running": case "needs_input":
                        active ??= ResourceId(job, "job_");
                        if (status == "needs_input") throw new ProviderRequestException("CloudRaker job needs input.", 422);
                        break;
                    default: throw new JsonException("Unknown CloudRaker job status.");
                }
                if (poll >= 120) throw new ProviderRequestException("CloudRaker job polling limit reached.", 504);
                if (poll > 0) await Task.Delay(TimeSpan.FromSeconds(1), clock, ct);
                using var get = new HttpRequestMessage(HttpMethod.Get, $"jobs/{active}");
                get.Headers.Add("Prefer", "wait=30");
                job = await SendAsync(client, get, ct);
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested && deadline.IsCancellationRequested)
        { throw new ProviderRequestException("CloudRaker job timed out.", 504); }
        finally
        {
            if (active != null)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { using var ignored = await client.PostAsync($"jobs/{active}/cancel", null, cleanup.Token); }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException) { }
            }
        }
    }
}
