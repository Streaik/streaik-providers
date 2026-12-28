using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class SovrGPTRegistration
{
    public static IServiceCollection AddSovrGPT(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SovrGPTProvider.Id, "https://sovrgpt.com/api/v1/");
        return services.AddProvider<SovrGPTProvider>(SovrGPTProvider.Id);
    }
}

internal sealed partial class SovrGPTProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IChatAudioRoutingProvider,
      ISpeechProvider, IStreamingSpeechEventsProvider, ITranscriptionProvider, INativeAudioTranscriptionProvider, IRerankingProvider
{
    internal const string Id = "sovrgpt";
    private static readonly (string Model, string[] Voices)[] SpeechModels =
    [
        ("supertonic-3", ["M1", "M2", "M3", "M4", "M5", "F1", "F2", "F3", "F4", "F5"]),
        ("cosyvoice-3", ["de-thorsten"]),
        ("voxtral-mini-tts", ["default-de", "default-en"])
    ];

    public bool UsesScopedChatOptions => true;
    protected override bool AcceptChatOptionEnvelopes => true;

    public bool IsSpeechModel(string model) => SpeechModels.Any(entry => model.Equals(entry.Model, StringComparison.OrdinalIgnoreCase)
        || model.StartsWith(entry.Model + "/voice/", StringComparison.OrdinalIgnoreCase)) || model.Contains("tts", StringComparison.OrdinalIgnoreCase);

    public bool IsTranscriptionModel(string model) => model.Contains("whisper", StringComparison.OrdinalIgnoreCase)
        || model.Contains("transcri", StringComparison.OrdinalIgnoreCase) || model.StartsWith("voxtral", StringComparison.OrdinalIgnoreCase)
        && !IsSpeechModel(model);

    protected override string ReadModelType(JsonElement row)
    {
        var model = String(row, "id") ?? "";
        return (String(row, "type") ?? String(row, "model_type"))?.ToLowerInvariant() switch
        {
            "speech" or "tts" or "text-to-speech" or "text_to_speech" => "speech",
            "transcription" or "asr" or "stt" or "speech-to-text" or "speech_to_text" => "transcription",
            "reranking" or "rerank" or "reranker" => "reranking",
            "language" or "chat" or "text" => "language",
            null or "model" => IsSpeechModel(model) ? "speech" : IsTranscriptionModel(model) ? "transcription"
                : model.Contains("rerank", StringComparison.OrdinalIgnoreCase) ? "reranking"
                : model.Contains("embed", StringComparison.OrdinalIgnoreCase) ? "unsupported" : "language",
            _ => "unsupported"
        };
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        var seen = new HashSet<(string, string?)>();
        await foreach (var model in base.ListModelsAsync(ct))
            if (model.Type != "unsupported" && seen.Add((model.Id, model.Type))) yield return model;

        foreach (var (model, voices) in SpeechModels)
        {
            if (seen.Add((model, "speech"))) yield return new() { Id = model, Name = model, Type = "speech", OwnedBy = "SovrGPT" };
            foreach (var voice in voices)
            {
                ct.ThrowIfCancellationRequested();
                var id = $"{model}/voice/{voice}";
                if (seen.Add((id, "speech"))) yield return new() { Id = id, Name = $"{model} {voice}", Type = "speech", OwnedBy = "SovrGPT", Tags = ["voice"] };
            }
        }
    }
}
