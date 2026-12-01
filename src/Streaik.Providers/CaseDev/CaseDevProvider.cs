using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class CaseDevProviderRegistration
{
    public static IServiceCollection AddCaseDev(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, CaseDevProvider.Id, "https://api.case.dev/");
        PublicMediaDelivery.AddClient(services, CaseDevProvider.StorageClient);
        return services.AddProvider<CaseDevProvider>(CaseDevProvider.Id);
    }
}

internal sealed partial class CaseDevProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, "llm/v1/"), IStreamingSpeechProvider,
        ITranscriptionProvider, IChatAudioRoutingProvider, ISkillReadProvider
{
    internal const string Id = "casedev";
    internal const string StorageClient = "casedev-storage";
    private const string TranscriptionModel = "universal-3-pro";
    private const string StreamingOnlyModel = "eleven_multilingual_v1";
    private static readonly string[] SpeechModels = ["eleven_monolingual_v1", StreamingOnlyModel, "eleven_multilingual_v2", "eleven_turbo_v2"];

    public bool IsSpeechModel(string model) => SpeechModels.Contains(model.Split('/', 2)[0], StringComparer.Ordinal);
    public bool IsTranscriptionModel(string model) => model == TranscriptionModel;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var speech in SpeechModels)
        {
            seen.Add(speech);
            yield return new Model { Id = speech, Name = speech, Type = "speech", OwnedBy = "case.dev",
                Description = speech == StreamingOnlyModel ? "Case.dev ElevenLabs text-to-speech (streaming only)." : "Case.dev ElevenLabs text-to-speech." };
        }
        seen.Add(TranscriptionModel);
        yield return new Model { Id = TranscriptionModel, Name = TranscriptionModel, Type = "transcription", OwnedBy = "case.dev" };
        await foreach (var model in base.ListModelsAsync(ct))
            if (!IsSpeechModel(model.Id) && seen.Add(model.Id)) yield return model;

        using var client = CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "voice/v1/voices");
        Bearer(key)(request.Headers);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) yield break; // Voice discovery is additive to the LLM catalog.
        var root = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var voices = root.ValueKind == JsonValueKind.Array ? root : Property(root, "voices");
        if (voices.ValueKind != JsonValueKind.Array) voices = Property(root, "data");
        foreach (var voice in Array(voices))
        {
            var voiceId = String(voice, "voice_id") ?? String(voice, "voiceId") ?? String(voice, "id");
            if (string.IsNullOrWhiteSpace(voiceId)) continue;
            foreach (var speech in SpeechModels)
            {
                var model = $"{speech}/{voiceId}";
                if (seen.Add(model)) yield return new Model { Id = model, Name = $"{speech}/{String(voice, "name") ?? voiceId}",
                    Type = "speech", OwnedBy = "case.dev", Tags = ["voice"], Description = String(voice, "description") };
            }
        }
    }

    private static JsonContent Body<T>(T payload) => JsonContent.Create(payload, options: Json);
}
