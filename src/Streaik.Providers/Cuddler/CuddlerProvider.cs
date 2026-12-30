using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class CuddlerRegistration
{
    public static IServiceCollection AddCuddler(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, CuddlerProvider.Id, "https://api.cuddler.ai/v1/");
        PublicMediaDelivery.AddClient(services, CuddlerProvider.Assets);
        return services.AddProvider<CuddlerProvider>(CuddlerProvider.Id, "Idempotency-Key");
    }
}

internal sealed partial class CuddlerProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, ISpeechProvider, IImageProvider, IStreamingImagesProvider, IVideoProvider
{
    internal const string Id = "cuddler", Assets = "cuddler-assets";
    private string Key => RequiredKey(credentials, Id);
    private static bool ImageTool(string model) => model is "image.upscale" or "image.remove_background";
    private static string? Kind(JsonElement row) => String(row, "kind") ?? String(row, "unit") switch
    {
        "image" => "image", "token" or "second" => "video", _ => null
    };

    private static Model Card(string id, string name, string kind, bool voice = false) => new()
    {
        Id = id, Name = name, OwnedBy = "Cuddler", Type = kind == "music" ? "speech" : kind,
        Tags = voice ? ["voice"] : null
    };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id))) yield break;
        using var client = clients.CreateClient(Id);
        var catalog = await NativeHttp.GetAsync<JsonElement>(client, "models", NativeHttp.Bearer(Key), ct);
        var seen = new HashSet<(string, string)>();
        foreach (var row in Array(Property(catalog, "data")))
        {
            var kind = Kind(row);
            if (kind is not ("image" or "video" or "speech" or "music") || Property(row, "enabled").ValueKind != JsonValueKind.True ||
                String(row, "id") is not { } id || !NativeVideoMedia.ValidId(id) || !seen.Add((id, kind))) continue;
            var name = String(row, "display_name") ?? id;
            yield return Card(id, name, kind);
            if (kind != "speech") continue;
            var voices = await OptionalList("voices?model=" + Uri.EscapeDataString(id));
            foreach (var voice in Array(Property(voices, "data")))
                if (String(voice, "id") is { } v && v.StartsWith("voice_", StringComparison.Ordinal) && NativeVideoMedia.ValidId(v) && seen.Add(($"{id}/{v}", kind)))
                    yield return Card($"{id}/{v}", $"{name} / {String(voice, "name") ?? v}", kind, true);
        }
        var tools = await OptionalList("tools");
        foreach (var row in Array(Property(tools, "data")))
        {
            if (Property(row, "enabled").ValueKind != JsonValueKind.True || String(row, "id") is not { } id ||
                !(ImageTool(id) || id == "video.upscale")) continue;
            var kind = ImageTool(id) ? "image" : "video";
            if (seen.Add((id, kind))) yield return Card(id, String(row, "display_name") ?? id, kind);
        }

        async Task<JsonElement> OptionalList(string path)
        {
            try { return await NativeHttp.GetAsync<JsonElement>(client, path, NativeHttp.Bearer(Key), ct); }
            catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.ServiceUnavailable) { return default; }
        }
    }

    private string? resolvedKind;
    internal async Task<string> ResolveTypeAsync(string model, CancellationToken ct)
    {
        if (ImageTool(model)) return "image";
        if (model == "video.upscale") return "video";
        if (model.Contains("/voice_", StringComparison.Ordinal)) return "speech";
        if (!NativeVideoMedia.ValidId(model)) throw new ProviderRequestException("Invalid Cuddler model.");
        using var client = clients.CreateClient(Id);
        var row = await NativeHttp.GetAsync<JsonElement>(client, "models/" + model, NativeHttp.Bearer(Key), ct);
        resolvedKind = Kind(row);
        return resolvedKind switch { "speech" or "music" => "speech", "image" or "video" => resolvedKind,
            _ => throw new ProviderRequestException("Unsupported Cuddler media type.", 422) };
    }

    private static decimal? Cost(JsonElement job)
    {
        var usage = Property(job, "usage");
        return ReportedProviderCost.Amount(Property(usage, "usd_micros")) / 1_000_000m ?? ReportedProviderCost.Amount(Property(usage, "usd"));
    }

    private JsonElement Details(JsonElement job)
    {
        var output = Property(job, "output");
        var urls = Array(Property(output, "images")).Select(image => String(image, "url") ?? "")
            .Append(String(output, "url") ?? "").Append(String(output, "last_frame_url") ?? "");
        var fields = job.EnumerateObject().Where(p => p.Name != "api_key_id").ToDictionary(p => p.Name, p => p.Value);
        return SafeMediaResult(JsonSerializer.SerializeToElement(fields, Json), Key, urls);
    }

    private async Task<JsonElement> RunAsync(string path, Dictionary<string, JsonElement> body, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        using var submit = MediaJob.Submit(path, body, Key, headers);
        using var accepted = await NativeHttp.SendAsync(client, submit, ct);
        var job = await NativeHttp.ReadAsync<JsonElement>(accepted, Json, ct);
        var id = MediaJob.JobId(job);
        return String(job, "status") switch
        {
            "succeeded" => job,
            "queued" or "running" => (await InferenceJob.WaitAsync(client, accepted, Id, Key, MediaJob.EmptyHeaders,
                $"{path}/{id}", "succeeded", TimeSpan.FromSeconds(2), ct, requireStatus: true)).Body,
            "failed" or "canceled" => throw new ProviderRequestException(NativeVideoMedia.Failure(job, Key, "Cuddler job failed or was canceled."), 502),
            _ => throw new JsonException("Unexpected Cuddler job status.")
        };
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var model = request.Model.Split('/', 2);
        var music = resolvedKind == "music" || model[0] is "lyria-3-pro" or "lyria-3" or "lyria-2" or "eleven-music-2.5";
        if (request.ResponseFormat is not (null or "mp3") || request.Speed != null)
            throw new ProviderRequestException("Cuddler supports MP3 without speed control.", 422);
        var body = Read(Id, request.AdditionalProperties, new HashSet<string> { "model", "input", "stream", "stream_format", "response_format" }, true);
        Set(body, "model", model[0]);
        if (music) Set(body, "prompt", request.Input);
        else if (!body.ContainsKey("dialogue"))
        {
            if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("Cuddler requires speech text or dialogue.");
            Set(body, "text", request.Input);
            if ((model.Length == 2 ? model[1] : request.Voice) is { } voice) NativeVideoMedia.Default(body, "voice_id", voice);
        }
        if (!music && request.Instructions != null) NativeVideoMedia.Default(body, "instructions", request.Instructions);
        if (request.ResponseFormat != null) Set(body, "output_format", request.ResponseFormat);
        var job = await RunAsync(music ? "music" : "speech", body, headers, ct);
        var url = String(Property(job, "output"), "url") ?? throw new JsonException("Missing Cuddler audio output.");
        using var assets = clients.CreateClient(Assets);
        var (data, mime) = await PublicMediaDelivery.DownloadBytesAsync(assets, url, "audio/mpeg", NativeVideoMedia.InlineLimit, ct);
        if (data.Count == 0) throw new IOException("Empty Cuddler audio.");
        var audio = new ByteArrayContent(data.Array!, data.Offset, data.Count);
        audio.Headers.ContentType = new(mime);
        var details = Details(job);
        return new SpeechProviderResponse(audio, ReportedProviderCost.Attach(Metadata(Id, details), Cost(job)))
            { Usage = NativeUsage(job), ResponseBody = details };
    }
}
