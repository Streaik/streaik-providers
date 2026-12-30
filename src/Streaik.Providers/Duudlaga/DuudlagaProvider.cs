using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class DuudlagaRegistration
{
    public static IServiceCollection AddDuudlaga(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, DuudlagaProvider.Id, "https://api.duudlaga.dev/v1/");
        return services.AddProvider<DuudlagaProvider>(DuudlagaProvider.Id);
    }
}

internal sealed class DuudlagaProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, ITranscriptionProvider, IChatAudioRoutingProvider, IRealtimeTokenProvider
{
    internal const string Id = "duudlaga";
    public bool IsSpeechModel(string model) => false;
    public bool IsTranscriptionModel(string model) => model == "duudlaga-stt-1";
    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct) => StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct);

    private async Task<JsonElement> Post(string model, string path, HttpContent? content, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Unknown Duudlaga model.", 404);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var message = new HttpRequestMessage(HttpMethod.Post, path) { Content = content };
        message.Headers.Authorization = new("Bearer", key);
        using var response = await NativeHttp.SendAsync(client, message, ct, errorCode: body => String(body, "error"));
        return NativeMediaOptions.SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key);
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = MediaJobs.FileOptions(Id, audio, options, "languages");
        var codes = fields.GetValueOrDefault("languages");
        var languages = codes.ValueKind == JsonValueKind.Array ? string.Join(',', codes.EnumerateArray().Select(c => c.GetString()))
            : NativeMediaOptions.StringOption(fields, "languages") ?? language ?? NativeMediaOptions.StringOption(fields, "language");
        using var form = new MultipartFormDataContent();
        if (!string.IsNullOrWhiteSpace(languages))
        {
            var list = languages.Split(',', StringSplitOptions.TrimEntries);
            if (list.Length > 3 || list.Any(string.IsNullOrWhiteSpace)) throw new ProviderRequestException("Select up to three languages.", 422);
            form.Add(new StringContent(string.Join(',', list)), "languages");
        }
        AddFile(form, "file", audio, mediaType, fileName);
        if (form.Headers.ContentLength > 64 * 1024 * 1024) throw new ProviderRequestException("Duudlaga accepts up to 64 MB.", 413);
        var raw = await Post(model, "stt/transcriptions", form, ct);
        return new() { Text = String(raw, "text") ?? throw new JsonException("Missing transcript."), Segments = [],
            DurationInSeconds = HttpFileTranscription.Number(raw, "duration_seconds"), ProviderMetadata = NativeMediaOptions.Metadata(Id, raw),
            Response = new() { ModelId = model, Timestamp = DateTime.UtcNow, Body = raw } };
    }

    public async Task<RealtimeTokenResponse> CreateRealtimeTokenAsync(string model, RealtimeTokenRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var raw = await Post(model, "stt/stream/token", null, ct);
        if (String(raw, "token") is not { Length: > 4 and <= 4096 } token || !token.StartsWith("dst_", StringComparison.Ordinal)
            || token.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_'))
            || !DateTimeOffset.TryParse(String(raw, "expires_at"), out var expiry) || expiry <= DateTimeOffset.UtcNow
            || ProviderModelJson.ReadInt32(raw, "expires_in") != 600) throw new JsonException("Invalid Duudlaga stream token.");
        return new() { Token = token, Url = "wss://api.duudlaga.dev/v1/stt/stream", ExpiresAt = expiry.ToUnixTimeSeconds() };
    }
}
