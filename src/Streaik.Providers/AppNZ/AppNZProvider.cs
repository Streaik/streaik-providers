using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class AppNZProviderRegistration
{
    public static IServiceCollection AddAppNZ(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, AppNZProvider.Id, "https://app.nz/");
        PublicMediaDelivery.AddClient(services, AppNZProvider.Assets);
        return services.AddProvider<AppNZProvider>(AppNZProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class AppNZProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, "v1/"), IMessagesProvider, IImageModelRoutingProvider,
      IStreamingImagesProvider, IStreamingSpeechProvider, ITranscriptionProvider, INativeAudioTranscriptionProvider,
      IStreamingTranscriptionProvider, IChatAudioRoutingProvider, IVideoProvider
{
    internal const string Id = "appnz";
    internal const string Assets = Id + "-assets";
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, prefix: "v1/");
    private readonly CompatibleTranscriptionEndpoints transcription = new(clients, credentials, Id, "v1/audio/transcriptions",
        includeResponseMetadata: true, batchResponseFormat: "verbose_json");
    private static readonly string[] Aliases = ["app/auto", "app/auto-code", "app/auto-fast", "app/auto-cheap", "app/auto-reasoning", "app/auto-vision", "app/auto-image"];

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamMessageAsync(request, headers, ct);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        var seen = new HashSet<string>(StringComparer.Ordinal) { "agent" };
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (model.Id.StartsWith(Id + "/", StringComparison.OrdinalIgnoreCase)) model.Id = model.Id[(Id.Length + 1)..];
            if (model.Id.Length == 0 || !seen.Add(model.Id)) continue;
            model.Type = Classify(model.Id, model.Type);
            yield return model;
        }
        foreach (var alias in Aliases)
            if (seen.Add(alias)) yield return new() { Id = alias, Name = alias, OwnedBy = "AppNZ", Type = Classify(alias) };
        yield return new() { Id = "agent", Name = "AppNZ agent", OwnedBy = "AppNZ", Type = "language", Tags = ["agent"],
            Description = "Runs a fresh AppNZ task using the provider options for that task." };
    }

    internal static bool IsAgentModel(string model) => model == "agent";
    public bool IsSpeechModel(string model) => Classify(model) == "speech";
    public bool IsTranscriptionModel(string model) => Classify(model) == "transcription";
    public Task<bool> IsImageModelAsync(string model, CancellationToken ct) => Task.FromResult(Classify(model) == "image");

    private static string Classify(string model, string? declared = null)
    {
        if (model is "app/auto-image" or "cutedsl-image") return "image";
        if (model == "appnz-tts" || AudioKind(model) is not null) return "speech";
        if (declared is { Length: > 0 } && declared.ToLowerInvariant() is not ("model" or "other")) return declared.ToLowerInvariant() switch
        {
            "chat" or "text" or "llm" => "language", "embeddings" => "embedding", "tts" => "speech", "stt" => "transcription",
            var type => type
        };
        var id = model.ToLowerInvariant();
        if (id.Contains("embed")) return "embedding";
        if (id.Contains("whisper") || id.Contains("transcrib")) return "transcription";
        if (id.Contains("tts")) return "speech";
        if (id.Contains("video") || id.Contains("seedance") || id.Contains("kling") || id.Contains("veo-")) return "video";
        return id.Contains("image") || id.Contains("flux") || id.Contains("seedream") ? "image" : "language";
    }

    private async Task<JsonElement> SendJsonAsync(HttpClient client, string key, HttpMethod method, string path,
        object? payload, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var response = await JsonAsync<JsonElement>(client, method, path, payload is null ? null : JsonContent.Create(payload, options: Json),
            "Bearer", key, headers, ct);
        if (response.ValueKind != JsonValueKind.Object || Property(response, "success").ValueKind == JsonValueKind.False)
            throw new JsonException("AppNZ returned an unsuccessful or invalid response.");
        return response;
    }

    private static bool ValidReference(string? value) => value is { Length: > 0 and <= 256 } && value is not ("." or "..")
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
}
