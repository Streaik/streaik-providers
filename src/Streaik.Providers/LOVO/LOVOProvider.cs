using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class LOVOProviderRegistration
{
    public static IServiceCollection AddLOVO(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, LOVOProvider.Id, "https://api.genny.lovo.ai/api/v1/");
        PublicMediaDelivery.AddClient(services, LOVOProvider.Assets);
        return services.AddProvider<LOVOProvider>(LOVOProvider.Id);
    }
}

internal sealed class LOVOProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, ISpeechProvider, IChatAudioRoutingProvider
{
    internal const string Id = "lovo";
    internal const string Assets = "lovo-assets";
    private const string Tts = "tts/";

    public bool IsSpeechModel(string model) => SpeakerId(model) is not null;
    public bool IsTranscriptionModel(string model) => false;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var key = credentials.GetApiKey(Id);
        if (string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var auth = Authenticate(key);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        const int limit = 1000;
        for (var page = 0; page <= 200; page++)
        {
            var root = await NativeHttp.GetAsync<JsonElement>(client, $"speakers?sort=displayName%3A1&page={page}&limit={limit}", auth, ct);
            var rows = root.ValueKind == JsonValueKind.Array ? root : FirstArray(root, "data", "items", "speakers", "results");
            foreach (var row in Array(rows))
            {
                var id = Read(row, "id", "speakerId", "speaker_id", "_id")?.Trim();
                if (string.IsNullOrWhiteSpace(id) || id.Contains('/') || !seen.Add(id)) continue;
                var name = Read(row, "displayName", "name") ?? id;
                var locale = Read(row, "locale", "language");
                var gender = Read(row, "gender");
                var styles = Array(FirstArray(row, "speakerStyles", "styles"))
                    .Select(style => style.ValueKind == JsonValueKind.String ? style.GetString() : Read(style, "id", "styleId", "speakerStyleId", "_id"))
                    .Where(style => !string.IsNullOrWhiteSpace(style)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                yield return new Model
                {
                    Id = Tts + id, OwnedBy = "LOVO", Type = "speech", Name = $"{name} ({locale ?? "und"}, {gender ?? "unknown"})",
                    Description = $"LOVO TTS speaker {id}. " + (styles.Length == 0 ? "No speaker styles exposed."
                        : $"Available styles: {string.Join(", ", styles)}. Set providerOptions.lovo.speakerStyle to use one."),
                    Tags = new[] { "voice", locale?.Replace('_', '-').ToLowerInvariant(), gender }.OfType<string>().ToArray()
                };
            }
            if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() == 0) yield break;
            if (int.TryParse(Read(root, "totalPages", "pageCount"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var pages))
            {
                if (page + 1 >= pages) yield break;
            }
            else if (int.TryParse(Read(root, "total", "count"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var total))
            {
                if ((page + 1) * limit >= total) yield break;
            }
            else if (rows.GetArrayLength() < limit) yield break;
        }
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var speaker = SpeakerId(request.Model) ?? throw new ProviderRequestException("LOVO requires a tts/<speaker-id> model.", 422);
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("LOVO requires text input.");
        var fields = NativeMediaOptions.Read(Id, request.AdditionalProperties, SpeechControls);
        var speed = request.Speed ?? 1d;
        var nativeSpeed = TakeOption(fields, "speed");
        if (request.Speed is null && nativeSpeed.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
            && (nativeSpeed.ValueKind != JsonValueKind.Number || !nativeSpeed.TryGetDouble(out speed)))
            throw new ProviderRequestException("LOVO speed must be a number.");
        if (!double.IsFinite(speed) || speed is < 0.05 or > 3)
            throw new ProviderRequestException("LOVO speed must be between 0.05 and 3.");
        var speakerStyle = TakeOption(fields, "speakerStyle");
        if (speakerStyle.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.String))
            throw new ProviderRequestException("LOVO speakerStyle must be a string.");
        if (speakerStyle.ValueKind == JsonValueKind.String && speakerStyle.GetString()?.Trim() is { Length: > 0 } style)
            NativeMediaOptions.Set(fields, "speakerStyle", style);
        NativeMediaOptions.Set(fields, "text", request.Input);
        NativeMediaOptions.Set(fields, "speaker", speaker);
        NativeMediaOptions.Set(fields, "speed", speed);

        var key = RequiredKey(credentials, Id);
        var auth = Authenticate(key);
        using var client = clients.CreateClient(Id);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        var token = deadline.Token;
        try
        {
            var (result, _) = await NativeHttp.PostJsonAsync(client, "tts/sync", fields, auth, headers, Json, token);
            var job = JobValue(result, "id", "jobId", "job_id");
            for (var poll = 0; ; poll++)
            {
                var status = JobValue(result, "status", "state")?.Trim().ToLowerInvariant();
                if (status is "failed" or "error" or "cancelled" or "canceled")
                    throw new ProviderRequestException("LOVO speech synthesis failed.", 502);
                if (AudioUrl(result) is { } url)
                {
                    var uri = PublicMediaDelivery.RequirePublicHttpsUri(url);
                    var fallback = AudioMime(Path.GetExtension(uri.AbsolutePath).TrimStart('.')) ?? AudioMime(request.ResponseFormat) ?? "audio/mpeg";
                    using var delivery = clients.CreateClient(Assets);
                    var (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, url, fallback, 20 * 1024 * 1024, token);
                    if (data.Length == 0) throw new IOException("LOVO returned empty audio.");
                    var audio = new ByteArrayContent(Convert.FromBase64String(data));
                    audio.Headers.ContentType = new(mime);
                    return new SpeechProviderResponse(audio, NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeResult(result, key, url)));
                }
                if (status is "completed" or "succeeded" or "success" || string.IsNullOrWhiteSpace(job) || job is "." or "..")
                    throw new ProviderRequestException("LOVO returned no usable audio or pending job.", 502);
                if (poll > 0) await Task.Delay(TimeSpan.FromSeconds(2), token);
                result = await NativeHttp.GetAsync<JsonElement>(client, $"tts/{Uri.EscapeDataString(job)}", auth, token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new ProviderRequestException("LOVO speech synthesis timed out.", 504);
        }
    }

    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "text", "speaker", "speakerId", "speaker_id", "voice", "stream", "stream_format", "response_format", "language", "instructions" };

    private static string? SpeakerId(string model)
        => model.StartsWith(Tts, StringComparison.OrdinalIgnoreCase) && model[Tts.Length..].Trim() is { Length: > 0 } id && !id.Contains('/') ? id : null;

    private static Action<System.Net.Http.Headers.HttpRequestHeaders> Authenticate(string key) => headers => headers.Add("X-API-KEY", key);

    private static JsonElement TakeOption(Dictionary<string, JsonElement> fields, string name)
    {
        JsonElement value = default;
        foreach (var key in fields.Keys.Where(key => key.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray())
            fields.Remove(key, out value);
        return value;
    }

    private static JsonElement Field(JsonElement root, string name)
    {
        if (root.ValueKind == JsonValueKind.Object)
            foreach (var item in root.EnumerateObject())
                if (item.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return item.Value;
        return default;
    }

    private static string? Read(JsonElement root, params string[] names)
        => names.Select(name => Field(root, name)).Select(value => value.ValueKind switch
            { JsonValueKind.String => value.GetString(), JsonValueKind.Number => value.GetRawText(), _ => null }).FirstOrDefault(text => !string.IsNullOrWhiteSpace(text));

    private static JsonElement FirstArray(JsonElement root, params string[] names)
        => names.Select(name => Field(root, name)).FirstOrDefault(value => value.ValueKind == JsonValueKind.Array);

    private static string? JobValue(JsonElement root, params string[] names) => Read(root, names) ?? Read(Field(root, "data"), names);

    private static string? AudioUrl(JsonElement root) => root.ValueKind switch
    {
        JsonValueKind.String when Uri.TryCreate(root.GetString(), UriKind.Absolute, out var url) && url.Scheme is "http" or "https" => root.GetString(),
        JsonValueKind.Array => root.EnumerateArray().Select(AudioUrl).FirstOrDefault(url => url is not null),
        JsonValueKind.Object => root.EnumerateObject().Where(item => AudioFields.Any(field => item.Name.Contains(field, StringComparison.OrdinalIgnoreCase)))
            .Select(item => AudioUrl(item.Value)).FirstOrDefault(url => url is not null),
        _ => null
    };

    private static readonly string[] AudioFields = ["url", "audio", "file", "result", "output", "data"];

    private static string? AudioMime(string? format) => format?.Trim().ToLowerInvariant() switch
    {
        "wav" or "wave" => "audio/wav", "ogg" or "opus" => "audio/ogg", "flac" => "audio/flac",
        "aac" => "audio/aac", "m4a" => "audio/mp4", "mp3" or "mpeg" => "audio/mpeg", _ => null
    };
}
