using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.VLMRun;

public static class VLMRunRegistration
{
    public static IServiceCollection AddVLMRun(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, VLMRunProvider.Id, "https://api.vlm.run/v1/");
        PublicMediaDelivery.AddClient(services, VLMRunProvider.Assets);
        return services.AddProvider<VLMRunProvider>(VLMRunProvider.Id);
    }
}

internal sealed partial class VLMRunProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IResponsesProvider,
        ITranscriptionProvider, IStreamingTranscriptionProvider, IRawAudioTranscriptionProvider, ISkillReadProvider
{
    internal const string Id = "vlmrun", Assets = "vlmrun-assets";
    private const string Gateway = "https://gateway.vlm.run/v1/openai/";
    private static readonly IReadOnlyDictionary<string, string> EmptyHeaders = new Dictionary<string, string>();
    private readonly CompatibleTranscriptionEndpoints _transcription = new(clients, credentials, Id, Gateway + "audio/transcriptions",
        includeResponseMetadata: true, acceptPlainText: true, acceptSubtitles: true, legacyMetadata: true, sanitizeResponseMetadata: true, bracketBatchArrays: true);

    public bool UsesScopedChatOptions => true;
    protected override bool AcceptChatOptionEnvelopes => true;
    protected override string ChatEndpointFor(string model) => IsOrion(model) ? "chat/completions" : Gateway + "chat/completions";
    internal static bool IsAgent(string model) => model.StartsWith("agent/", StringComparison.OrdinalIgnoreCase);
    private static bool IsOrion(string model) => model.StartsWith("vlmrun-orion-", StringComparison.OrdinalIgnoreCase);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { Length: > 0 } key || string.IsNullOrWhiteSpace(key)) yield break;
        var seen = new HashSet<(string, string)>();
        await foreach (var model in StaticModelListing.ListAsync(Id, key, ct))
            if (seen.Add((model.Id, "language"))) yield return model;
        await foreach (var model in GatewayModelsAsync(key, ct))
            if (seen.Add((model.Id, model.Type!))) yield return model;
        using var client = CreateClient();
        JsonElement agents;
        try { agents = await NativeHttp.GetAsync<JsonElement>(client, "agent", Bearer(key), ct); }
        catch (HttpRequestException e) when ((int?)e.StatusCode is 403 or 404) { yield break; }
        foreach (var item in Array(agents.ValueKind == JsonValueKind.Array ? agents : Property(agents, "data")))
        {
            if (String(item, "name") is not { Length: > 0 } name || !seen.Add(($"agent/{name}", "language"))) continue;
            yield return new() { Id = $"agent/{name}", Name = $"agent/{name}", OwnedBy = "VLMRun", Type = "language", Tags = ["agent"],
                Description = String(item, "description"), Created = ProviderModelJson.ReadCreated(item) ?? Created(String(item, "created_at")) };
        }
    }

    private async IAsyncEnumerable<Model> GatewayModelsAsync(string key, [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        var catalog = await NativeHttp.GetAsync<JsonElement>(client, Gateway + "models", Bearer(key), ct);
        foreach (var item in Array(Property(catalog, "data")))
        {
            var task = String(item, "task");
            if (String(item, "id") is not { Length: > 0 } model || task is not (null or "chat" or "transcribe")) continue;
            yield return new() { Id = model, Name = String(item, "name") ?? model, Type = task == "transcribe" ? "transcription" : "language",
                OwnedBy = String(item, "owned_by") ?? "VLMRun", Created = ProviderModelJson.ReadCreated(item), Description = String(item, "description"),
                ContextWindow = ReadContextWindow(item), MaxTokens = ReadMaxTokens(item) };
        }
    }

    internal async Task<string?> ResolveModelTypeAsync(string model, CancellationToken ct)
    {
        if (IsAgent(model) || IsOrion(model)) return "language";
        var language = false;
        await foreach (var item in GatewayModelsAsync(ApiKey(), ct))
        {
            if (item.Id != model) continue;
            if (item.Type == "transcription") return item.Type;
            language = true;
        }
        return language ? "language" : null;
    }

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _transcription.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _transcription.NativeAsync(model, request, headers, ct, emulateStreaming: true, bracketArrays: true);

    public IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct) => _transcription.StreamAsync(request, headers, ct, emulateStreaming: true);

    private static long? Created(string? value) => DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
        System.Globalization.DateTimeStyles.AssumeUniversal, out var time) ? time.ToUnixTimeSeconds() : null;

    private static JsonElement Safe(JsonElement value, string key) => NativeMediaOptions.SafeResult(AgentWireMetadata.Safe(value), key);

    private static string Segment(string id) => id is { Length: > 0 and <= 200 } && id is not ("." or "..")
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or ':' or '.')
        ? Uri.EscapeDataString(id) : throw new ProviderRequestException("Invalid VLMRun identifier.", 422);
}
