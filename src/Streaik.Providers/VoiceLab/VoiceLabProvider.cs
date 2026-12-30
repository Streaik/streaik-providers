using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class VoiceLabRegistration
{
    public static IServiceCollection AddVoiceLab(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, VoiceLabProvider.Id, (_, client) =>
        {
            client.BaseAddress = new("https://api.voicelab.uz/v1/");
            client.Timeout = TimeSpan.FromSeconds(215);
        });
        PublicMediaDelivery.AddClient(services, VoiceLabProvider.Assets);
        return services.AddProvider<VoiceLabProvider>(VoiceLabProvider.Id, "Idempotency-Key");
    }
}

internal sealed partial class VoiceLabProvider(IHttpClientFactory clients, IProviderCredentials credentials, TimeProvider? clock = null)
    : IModelListingProvider, IChatAudioRoutingProvider, ITranscriptionProvider, ISpeechProvider, IStreamingSpeechEventsProvider,
      IRealtimeTokenProvider, IRealtimeSessionProvider
{
    internal const string Id = "voicelab", Assets = "voicelab-assets", Sado = "sado-v2-live";
    private const string Live = "lison-v2-live", Stt = "stt";
    private string Key => RequiredKey(credentials, Id);
    private static bool Segment(string? value) => value is { Length: > 0 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    public bool IsSpeechModel(string model) => model is not (Live or Stt or Sado) && model.Split('/') is { Length: 1 or 3 } parts && parts.All(Segment);
    public bool IsTranscriptionModel(string model) => model == Stt;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { Length: > 0 } key) yield break;
        yield return new() { Id = Stt, Name = "VoiceLab STT", Type = "transcription", Tags = ["realtime"], OwnedBy = Id };
        yield return new() { Id = Sado, Name = "Sado v2 Live", Type = "transcription", Tags = ["realtime"], OwnedBy = Id };
        yield return new() { Id = Live, Name = "Lison v2 Live", Type = "audio", Tags = ["agent", "realtime"], OwnedBy = Id };
        using var client = clients.CreateClient(Id);
        JsonElement catalog;
        try { catalog = await NativeHttp.GetAsync<JsonElement>(client, "tts/languages", NativeHttp.Bearer(key), ct); }
        catch (UpstreamHttpException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Forbidden) { yield break; }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var model in Array(Property(catalog, "models")))
        {
            var id = String(model, "id");
            if (id is null || !Segment(id) || !seen.Add(id)) continue;
            var name = String(model, "name") ?? id;
            yield return new() { Id = id, Name = name, Description = String(model, "description"), OwnedBy = Id, Type = "speech", Tags = ["realtime"] };
            foreach (var lang in Array(Property(model, "languages")).Select(x => x.GetString()).Distinct())
            {
                if (!Segment(lang)) continue;
                var page = 1;
                while (true)
                {
                    JsonElement result;
                    try
                    {
                        result = await NativeHttp.GetAsync<JsonElement>(client,
                            $"voices?language={lang}&model_id={id}&page_size=100&page={page}", NativeHttp.Bearer(key), ct);
                    }
                    catch (UpstreamHttpException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Forbidden) { break; }
                    foreach (var voice in Array(Property(result, "data")))
                    {
                        var voiceId = String(voice, "id");
                        var route = $"{id}/{lang}/{voiceId}";
                        if (!Segment(voiceId) || String(voice, "language") != lang || !seen.Add(route)) continue;
                        // Model cards persist in clients. Never put a signed audio_url on them.
                        var description = string.Join(" · ", new[] { "gender", "kind", "visibility", "description" }
                            .Select(field => String(voice, field)).Where(x => !string.IsNullOrWhiteSpace(x)));
                        yield return new() { Id = route, Name = $"{String(voice, "display_name") ?? voiceId} ({lang}, {name})",
                            Description = description, OwnedBy = Id, Type = "speech", Tags = ["voice", "realtime"] };
                    }
                    var pagination = Property(result, "pagination");
                    if (Property(pagination, "has_next").ValueKind != JsonValueKind.True) break;
                    if (ProviderModelJson.ReadInt32(pagination, "next_page") is not int next || next <= page || next > 100000)
                        throw new JsonException("Invalid VoiceLab pagination.");
                    page = next;
                }
            }
        }
    }
}
