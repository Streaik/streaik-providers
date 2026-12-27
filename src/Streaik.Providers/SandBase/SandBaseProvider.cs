using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class SandBaseRegistration
{
    public static IServiceCollection AddSandBase(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SandBaseProvider.Id, "https://api.sandbase.ai/v1/");
        PublicMediaDelivery.AddClient(services, SandBaseProvider.Assets);
        return services.AddProvider<SandBaseProvider>(SandBaseProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class SandBaseProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), IResponsesProvider, IMessagesProvider, INativeChatOptionsProvider
{
    internal const string Id = "sandbase";
    internal const string Assets = "sandbase-assets";
    internal const string SessionTool = "create_sandbase_agent_session";
    internal const string ReceiptPrefix = "sandbase-create-session-";
    private const string AgentPrefix = "agent/";
    public bool UsesScopedChatOptions => true;
    protected override bool AcceptChatOptionEnvelopes => true;
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01",
        providerOptionsEnvelope: true, legacyMetadata: true);

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsAgent(request.Model)) return await text.CreateResponseAsync(request, headers, ct);
        await foreach (var part in AgentTurnAsync(request, headers, false, ct))
            switch (part)
            {
                case ResponseCompleted completed: return completed.Response;
                case ResponseFailed failed: return failed.Response;
                case ResponseIncompleteEvent incomplete: return incomplete.Response;
            }
        throw new IOException("SandBase did not return a terminal agent response.");
    }

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => IsAgent(request.Model) ? AgentTurnAsync(request, headers, true, ct) : text.StreamResponseAsync(request, headers, ct);
    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateMessageAsync(request, headers, ct);
    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamMessageAsync(request, headers, ct);

    internal static bool IsAgent(string? model) => model?.StartsWith(AgentPrefix, StringComparison.OrdinalIgnoreCase) == true;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        foreach (var model in await ModelsAsync(ct)) yield return model;
        var known = new HashSet<string>(StringComparer.Ordinal);
        using var client = CreateClient();
        var auth = ChatAuth();
        await foreach (var agent in PagesAsync(client, auth, "agents", optional: true, ct))
        {
            var id = String(agent, "id");
            if (!ValidSegment(id) || !known.Add(id!) || Property(agent, "archived_at").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)) continue;
            yield return new() { Id = AgentPrefix + id, Name = String(agent, "name") ?? id!, OwnedBy = "SandBase", Type = "language",
                Tags = ["agent"], Created = ProviderModelJson.ReadCreated(agent), Description = String(agent, "description") };
        }
    }

    internal async Task<string?> ResolveModelTypeAsync(string model, CancellationToken ct)
    {
        if (IsAgent(model)) return "language";
        var entries = (await ModelsAsync(ct)).Where(entry => entry.Id == model).ToArray();
        return entries.Any(entry => entry.Type == "language") ? "language" : entries.FirstOrDefault()?.Type;
    }

    private async Task<Model[]> ModelsAsync(CancellationToken ct)
    {
        var raw = await FetchModelsAsync(ApiKey(), ct);
        return Array(Property(raw, "data")).Where(m => Property(m, "active").ValueKind != JsonValueKind.False)
            .SelectMany(row => Types(row).Select(type => new Model
            {
                Id = String(row, "id") ?? "", Name = String(row, "name") ?? String(row, "id") ?? "", Type = type,
                OwnedBy = String(row, "owned_by") ?? "SandBase", Description = String(row, "description"), Created = ProviderModelJson.ReadCreated(row),
                ContextWindow = ReadContextWindow(row), MaxTokens = ReadMaxTokens(row), Tags = type == "video" ? ["video"] : null
            })).Where(m => m.Id.Length > 0).DistinctBy(m => (m.Id, m.Type)).ToArray();
    }

    private static IEnumerable<string> Types(JsonElement row)
    {
        var tags = Array(Property(row, "capability_tags")).Where(t => t.ValueKind == JsonValueKind.String)
            .Select(t => t.GetString()!.ToLowerInvariant()).ToArray();
        var type = String(row, "type")?.ToLowerInvariant();
        var video = type == "video" || tags.Any(t => t.Contains("video"));
        var image = type == "image" || tags.Any(t => !t.Contains("video") && (t.Contains("image") || t.Contains("upscale")));
        var speech = type == "speech" || tags.Any(t => !t.Contains("video") && !t.Contains("speech-to-text") && !t.Contains("transcri")
            && (t.Contains("audio") || t.Contains("speech") || t.Contains("music")));
        var transcription = type == "transcription" || tags.Any(t => t.Contains("speech-to-text") || t.Contains("transcri"));
        if (type is "language" or "chat" || tags.Any(t => t is "language" or "chat" or "llm" or "text-generation" or "text-to-text")
            || !(video || image || speech || transcription)) yield return "language";
        if (video) yield return "video";
        if (image) yield return "image";
        if (speech) yield return "speech";
    }

    private static async IAsyncEnumerable<JsonElement> PagesAsync(HttpClient client, Action<System.Net.Http.Headers.HttpRequestHeaders> auth,
        string path, bool optional, [EnumeratorCancellation] CancellationToken ct)
    {
        string? page = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        do
        {
            JsonElement raw;
            try { raw = await NativeHttp.GetAsync<JsonElement>(client, $"{path}?limit=100" + (page is null ? "" : "&page=" + Uri.EscapeDataString(page)), auth, ct, Json); }
            catch (Exception ex) when (optional && !ct.IsCancellationRequested && ex is HttpRequestException or ProviderRequestException or JsonException or OperationCanceledException)
            { yield break; }
            foreach (var item in Array(Property(raw, "data"))) yield return item;
            page = String(raw, "next_page");
        } while (page is { Length: > 0 and <= 2000 } && seen.Count < 100 && seen.Add(page));
    }

    private static bool ValidSegment(string? value) => value is { Length: > 0 and <= 240 } && value is not ("." or "..")
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
    private static string Segment(string? value) => ValidSegment(value) ? value! : throw new ProviderRequestException("Invalid SandBase resource ID.");
    private static JsonElement Value<T>(T value) => JsonSerializer.SerializeToElement(value, Json);
}
