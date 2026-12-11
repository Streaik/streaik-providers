using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.SunoAPI;

public static class SunoAPIRegistration
{
    public static IServiceCollection AddSunoAPI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SunoAPIProvider.Id, "https://api.sunoapi.org/");
        PublicMediaDelivery.AddClient(services, SunoAPIProvider.Assets);
        return services.AddProvider<SunoAPIProvider>(SunoAPIProvider.Id);
    }
}

internal sealed class SunoAPIProvider(IHttpClientFactory clients, IProviderCredentials credentials, IConfiguration configuration)
    : IModelListingProvider, ISpeechProvider
{
    internal const string Id = "sunoapi", Assets = "sunoapi-assets";
    private const string Generate = "api/v1/generate";
    private static readonly string[] Models = ["V4", "V4_5", "V4_5ALL", "V4_5PLUS", "V5", "V6", "V6_MINI", "V6_WILD"];
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "input", "callBackUrl", "stream", "stream_format", "response_format", "voice", "speed", "language", "instructions" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        if (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id))) yield break;
        foreach (var model in Models)
        {
            ct.ThrowIfCancellationRequested();
            yield return new() { Id = model, OwnedBy = "SunoAPI", Name = "Suno Generate " + model, Type = "speech" };
        }
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = RequiredKey(credentials, Id);
        var prompt = request.Input?.Trim();
        if (string.IsNullOrEmpty(prompt)) throw new ProviderRequestException("Suno requires a nonempty prompt.");
        var model = request.Model?.Trim().ToUpperInvariant() ?? "V6";
        if (!Models.Contains(model, StringComparer.Ordinal)) throw new ProviderRequestException("Unknown Suno model.", 404);
        var callback = configuration[$"Providers:{Id}:CallbackUrl"];
        if (!Uri.TryCreate(callback, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
            || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            throw new ProviderRequestException("Configure Providers:sunoapi:CallbackUrl with an absolute HTTP(S) URL on the gateway host.", 503);

        var body = NativeMediaOptions.Read(Id, request.AdditionalProperties, Reserved);
        var customMode = body.LastOrDefault(pair => pair.Key.Equals("customMode", StringComparison.OrdinalIgnoreCase)).Value;
        if (customMode.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.True or JsonValueKind.False))
            throw new ProviderRequestException("Suno customMode must be a boolean.");
        if (customMode.ValueKind != JsonValueKind.True && prompt.Length > 3000)
            throw new ProviderRequestException("Suno non-custom prompts must not exceed 3000 characters.");
        NativeMediaOptions.Set(body, "prompt", prompt);
        NativeMediaOptions.Set(body, "model", model);
        NativeMediaOptions.Set(body, "customMode", customMode.ValueKind == JsonValueKind.True);
        if (!body.Keys.Contains("instrumental", StringComparer.OrdinalIgnoreCase)) NativeMediaOptions.Set(body, "instrumental", false);
        NativeMediaOptions.Set(body, "callBackUrl", callback);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            using var api = clients.CreateClient(Id);
            var auth = NativeHttp.Bearer(key);
            var start = await NativeHttp.PostAsync<Dictionary<string, JsonElement>, JsonElement>(api, Generate, body, auth, headers, Json, timeout.Token);
            CheckCode(start);
            var task = String(Property(start, "data"), "taskId");
            if (string.IsNullOrWhiteSpace(task)) throw new JsonException("Suno did not return a task ID.");
            while (true)
            {
                var status = await NativeHttp.GetAsync<JsonElement>(api, $"{Generate}/record-info?taskId={Uri.EscapeDataString(task)}", auth, timeout.Token);
                CheckCode(status);
                var data = Property(status, "data");
                switch (String(data, "status")?.ToUpperInvariant())
                {
                    case "SUCCESS": return await DownloadAsync(status, data, task, key, timeout.Token);
                    case "PENDING": case "TEXT_SUCCESS": case "FIRST_SUCCESS": break;
                    case "CREATE_TASK_FAILED": case "GENERATE_AUDIO_FAILED": case "CALLBACK_EXCEPTION": case "SENSITIVE_WORD_ERROR":
                        throw new ProviderRequestException("Suno could not generate audio for this task.", 422);
                    default: throw new JsonException("Suno returned an unrecognized task state.");
                }
                await Task.Delay(TimeSpan.FromSeconds(2), timeout.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            throw new ProviderRequestException("Suno did not finish generating audio in time.", 504);
        }
    }

    private async Task<HttpResponseMessage> DownloadAsync(JsonElement status, JsonElement data, string task, string key, CancellationToken ct)
    {
        var tracks = Array(Property(Property(data, "response"), "sunoData")).ToArray();
        var url = tracks.Select(track => String(track, "audioUrl")).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        if (url is null) throw new JsonException("Suno completed without an audio URL.");
        using var delivery = clients.CreateClient(Assets);
        var (audio, mime) = await PublicMediaDelivery.DownloadAsync(delivery, url, "audio/mpeg", 25 * 1024 * 1024, ct);
        var content = new ByteArrayContent(Convert.FromBase64String(audio));
        content.Headers.ContentType = new MediaTypeHeaderValue(mime);
        var raw = NativeMediaOptions.SafeResult(status, key, url);
        foreach (var track in tracks)
            foreach (var name in new[] { "audioUrl", "streamAudioUrl", "sourceAudioUrl", "sourceStreamAudioUrl", "imageUrl", "sourceImageUrl" })
                if (String(track, name) is { } asset && asset != url) raw = NativeMediaOptions.SafeResult(raw, key, asset);
        return new SpeechProviderResponse(content, NativeMediaOptions.Metadata(Id, new { taskId = task, status = "SUCCESS", raw }));
    }

    private static void CheckCode(JsonElement reply)
    {
        if (Property(reply, "code") is { ValueKind: JsonValueKind.Number } code && code.TryGetInt32(out var status) && status != 200)
            throw new ProviderRequestException("Suno rejected the generation request.", status is >= 400 and <= 599 ? status : 502);
    }
}
