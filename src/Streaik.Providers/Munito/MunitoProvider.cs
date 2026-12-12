using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Munito;

public static class MunitoProviderRegistration
{
    public static IServiceCollection AddMunito(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, MunitoProvider.Id, MunitoProvider.Global);
        return services.AddProvider<MunitoProvider>(MunitoProvider.Id, "anthropic-version", "anthropic-beta", MunitoProvider.ServiceTier);
    }
}

internal sealed partial class MunitoProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IResponsesProvider, IMessagesProvider, IChatAudioRoutingProvider
{
    internal const string Id = "munito";
    internal const string Global = "https://api.munito.ai/inference/v1/";
    internal const string ServiceTier = "munito-service-tier";
    private const string Europe = "https://api.eu.munito.ai/inference/v1/";
    private const string AutoOcr = "munito/ocr-auto", LightOnOcr = "lightonai/lightonocr-2-1b", Transcription = "google/gemma-4-12b";
    private const string Cygnet = "blockbrain/cygnet", Decider = "perplexity-ai/pplx-decider-v1.2";
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01", providerOptionsEnvelope: true, legacyMetadata: true);

    internal static bool IsOcr(string model) => model.Contains("ocr", StringComparison.OrdinalIgnoreCase);
    public bool IsSpeechModel(string model) => false;
    public bool IsTranscriptionModel(string model) => model.Equals(Transcription, StringComparison.OrdinalIgnoreCase);

    protected override bool AcceptChatOptionEnvelopes => true;

    private static (string Id, string Name, string Type)[] SpecialModels =>
        [(Transcription, "Gemma 4 12B (transcription)", "transcription"), (Cygnet, "Cygnet", "decision"),
         (Decider, "PPLX Decider v1.2", "decision"), (AutoOcr, "Munito OCR (auto)", "language"), (LightOnOcr, "LightOnOCR 2 1B", "language")];

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        var known = SpecialModels.ToDictionary(item => item.Id, StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (!seen.Add(model.Id)) continue;
            if (known.TryGetValue(model.Id, out var item)) { model.Name = item.Name; model.Type = item.Type; }
            else if (model.Type == "model" || IsOcr(model.Id)) model.Type = "language";
            yield return model;
        }
        foreach (var item in SpecialModels)
            if (seen.Add(item.Id)) yield return new() { Id = item.Id, Name = item.Name, Type = item.Type, OwnedBy = Id };
    }

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamResponseAsync(request, headers, ct);

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamMessageAsync(request, headers, ct);

    public override Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => IsOcr(request.Model) ? RecognizeAsync(request, headers, ct) : base.CompleteChatAsync(request, headers, ct);

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (IsOcr(request.Model)) yield return NativeTextTask.Completed(await RecognizeAsync(request, headers, ct));
        else await foreach (var part in base.StreamChatAsync(request, headers, ct)) yield return part;
    }

    private static string Endpoint(Dictionary<string, JsonElement> fields, string path)
    {
        if (!fields.Remove("region", out var region) || region.ValueKind == JsonValueKind.Null) return Global + path;
        return (region.ValueKind == JsonValueKind.String ? region.GetString()?.ToLowerInvariant() : null) switch
        {
            "" or "global" => Global + path,
            "eu" => Europe + path,
            _ => throw new ProviderRequestException("Munito region must be global or eu.")
        };
    }
}
