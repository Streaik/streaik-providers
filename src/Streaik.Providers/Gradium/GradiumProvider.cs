using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class GradiumProviderRegistration
{
    public static IServiceCollection AddGradium(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, GradiumProvider.Id, (sp, client) =>
            client.BaseAddress = new Uri(sp.RequestSetting(GradiumProvider.Id, "Region")?.ToLowerInvariant() switch
            {
                null or "eu" => "https://eu.api.gradium.ai/",
                "us" => "https://us.api.gradium.ai/",
                "global" => "https://api.gradium.ai/",
                _ => throw new ProviderRequestException("Gradium Region must be eu, us, or global.")
            }));
        return services.AddProvider<GradiumProvider>(GradiumProvider.Id);
    }
}

internal sealed partial class GradiumProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, ISpeechProvider, IStreamingSpeechEventsProvider, IChatAudioRoutingProvider,
        ITranscriptionProvider, INativeAudioTranscriptionProvider
{
    internal const string Id = "gradium";
    private const string DefaultModel = "default";

    public bool IsTranscriptionModel(string model) => model.Equals(DefaultModel, StringComparison.OrdinalIgnoreCase);
    public bool IsSpeechModel(string model) => model.IndexOf('/') is > 0 and var delimiter && delimiter < model.Length - 1;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var key = credentials.GetApiKey(Id);
        if (string.IsNullOrWhiteSpace(key)) yield break;
        yield return new() { Id = DefaultModel, Name = DefaultModel, Type = "transcription", OwnedBy = "Gradium",
            Description = "Gradium speech-to-text transcription model." };

        using var client = clients.CreateClient(Id);
        const int pageSize = 100;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var skip = 0; ; skip += pageSize)
        {
            var body = await NativeHttp.GetAsync<JsonElement>(client,
                FormattableString.Invariant($"api/voices/?skip={skip}&limit={pageSize}&include_catalog=true"), h => h.Add("x-api-key", key), ct);
            var voices = body;
            if (body.ValueKind == JsonValueKind.Object)
            {
                foreach (var field in new[] { "data", "items", "voices", "results" })
                    if (Property(body, field) is { ValueKind: JsonValueKind.Array or JsonValueKind.Object } page)
                    { voices = page; break; }
            }
            var added = false;
            foreach (var item in voices.ValueKind == JsonValueKind.Object ? new[] { voices } : Array(voices))
            {
                var id = String(item, "uid") ?? String(item, "voice_id") ?? String(item, "voiceId") ?? String(item, "id");
                if (string.IsNullOrWhiteSpace(id) || !seen.Add(id.Trim())) continue;
                added = true;
                var name = String(item, "name");
                var language = String(item, "language")?.Trim();
                yield return new() { Id = $"{DefaultModel}/{id.Trim()}", Name = $"{(string.IsNullOrWhiteSpace(name) ? id.Trim() : name.Trim())} ({(string.IsNullOrWhiteSpace(language) ? "unknown" : language)})",
                    Type = "speech", OwnedBy = "Gradium", Description = String(item, "description"),
                    Tags = new[] { "voice", language }.Concat(Array(Property(item, "tags")).Where(tag => tag.ValueKind == JsonValueKind.String)
                        .Select(tag => tag.GetString())).OfType<string>().Where(tag => !string.IsNullOrWhiteSpace(tag)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() };
            }
            if (voices.ValueKind != JsonValueKind.Array || voices.GetArrayLength() < pageSize || !added) yield break;
        }
    }

    private async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, HttpContent content, string accept,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = content };
        request.Headers.Add("x-api-key", RequiredKey(credentials, Id));
        request.Headers.Accept.ParseAdd(accept);
        NativeHttp.ApplyHeaders(request, headers);
        return await NativeHttp.SendAsync(client, request, ct);
    }

    private static Dictionary<string, string> SafeHeaders(HttpResponseMessage response)
        => NativeHttp.SafeResponseMetadataHeaders(response.Headers.Concat(response.Content.Headers)
                .GroupBy(header => header.Key, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => (string?)string.Join(", ", group.SelectMany(header => header.Value))))
            .ToDictionary(header => header.Key, header => header.Value!, StringComparer.OrdinalIgnoreCase);

    private static async IAsyncEnumerable<JsonElement> ReadEventsAsync(HttpResponseMessage response, [EnumeratorCancellation] CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var document = JsonDocument.Parse(line);
            yield return document.RootElement.Clone();
        }
    }
}
