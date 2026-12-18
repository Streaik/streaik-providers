using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Simplismart;

public static class SimplismartRegistration
{
    public static IServiceCollection AddSimplismart(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SimplismartProvider.Id, "https://api.simplismart.live/");
        return services.AddProvider<SimplismartProvider>(SimplismartProvider.Id);
    }
}

internal sealed partial class SimplismartProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IImageModelRoutingProvider,
      IStreamingImagesProvider, ITranscriptionProvider, INativeAudioTranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "simplismart";
    private const string Flux = "infer/flux", WhisperV2 = "v2/infer/whisper", WhisperV3 = "infer/whisper";

    private static readonly (string Id, string Owner)[] LanguageModels =
    [
        ("meta-llama/Meta-Llama-3.1-8B-Instruct", "Meta"),
        ("RedHatAI/Llama-3.3-70B-Instruct-FP8-dynamic", "RedHatAI"),
        ("llama3_1", "Meta"),
        ("RedHatAI/DeepSeek-R1-Distill-Llama-70B-FP8-dynamic", "RedHatAI"),
        ("google/gemma-3-1b-it", "Google"), ("google/gemma-3-4b-it", "Google"), ("google/gemma-3-27b-it", "Google"),
        ("Qwen/Qwen3-14B", "Qwen"), ("RedHatAI/QwQ-32B-FP8-dynamic", "RedHatAI"),
        ("RedHatAI/DeepSeek-R1-Distill-Qwen-32B-FP8-dynamic", "RedHatAI"),
        ("RedHatAI/Mixtral-8x7B-Instruct-v0.1-FP8", "RedHatAI"), ("mistralai/Devstral-Small-2505", "MistralAI")
    ];

    protected override bool AcceptChatOptionEnvelopes => true;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        foreach (var (id, owner) in LanguageModels)
        {
            ct.ThrowIfCancellationRequested();
            yield return new() { Id = id, Name = id[(id.LastIndexOf('/') + 1)..], OwnedBy = owner, Type = "language" };
        }
        yield return new() { Id = Flux, Name = "Flux", OwnedBy = "Simplismart", Type = "image" };
        yield return new() { Id = WhisperV2, Name = "Whisper V2", OwnedBy = "Simplismart", Type = "transcription" };
        yield return new() { Id = WhisperV3, Name = "Whisper V3", OwnedBy = "Simplismart", Type = "transcription" };
    }

    public Task<bool> IsImageModelAsync(string model, CancellationToken ct) => Task.FromResult(model == Flux);
    public bool IsSpeechModel(string model) => false;
    public bool IsTranscriptionModel(string model) => model is WhisperV2 or WhisperV3
        || model.Equals("whisper-v2", StringComparison.OrdinalIgnoreCase);

    private async Task<(JsonElement Body, Dictionary<string, string?> Headers)> InferAsync(string path,
        IReadOnlyDictionary<string, JsonElement> payload, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, path, payload, ChatAuth(), headers, Json, ct);
        return (body, NativeHttp.SafeResponseMetadataHeaders(upstream));
    }
}
