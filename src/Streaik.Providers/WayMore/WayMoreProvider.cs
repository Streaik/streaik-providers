using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class WayMoreRegistration
{
    public static IServiceCollection AddWayMore(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, WayMoreProvider.Id, (_, client) =>
        {
            client.BaseAddress = new("https://chat.waymore.ai/v1/");
            client.Timeout = TimeSpan.FromMinutes(10);
        });
        InferenceResponseHeaders.Register(services, WayMoreProvider.Id, "X-Reasoning-Effort", "X-Reasoning-Effort-Client",
            "X-Reasoning-Effort-Resolved", "X-Reasoning-Effort-Applied");
        return services.AddProvider<WayMoreProvider>(WayMoreProvider.Id, "anthropic-version");
    }
}

internal sealed partial class WayMoreProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id, errorCode: Code), INativeChatOptionsProvider, IMessagesProvider
{
    internal const string Id = "waymore";
    internal const string Ocr = "ocr", Research = "research";
    private readonly BearerTextEndpoints messages = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01",
        messagesApiKeyOnly: true, providerOptionsEnvelope: true, legacyMetadata: true, errorCode: Code);
    private static string? Code(JsonElement body) => String(Property(body, "error"), "code");
    protected override string ReadModelType(JsonElement model) => "language";
    protected override int? ReadMaxTokens(JsonElement model) => ProviderModelJson.ReadInt32(model, "max_output");
    protected override string ReadModelDescription(JsonElement row) => string.Join("; ", new[]
        { "capabilities", "reasoning_effort", "reasoning_effort_levels" }.Where(field => Property(row, field).ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
        .Select(field => $"{field}: {Property(row, field)}"));

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        await foreach (var model in base.ListModelsAsync(ct)) yield return model;
        yield return new() { Id = Research, Type = "language", OwnedBy = Id, Name = "Deep Research", Tags = ["agent"] };
        yield return new() { Id = Ocr, Type = "language", OwnedBy = Id, Name = "PDF OCR", Description = "Upload one PDF and retrieve its extracted text." };
    }

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => messages.CreateMessageAsync(request, headers, ct);
    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => messages.StreamMessageAsync(request, headers, ct);

    protected override object BuildCompatiblePayload(ChatCompletionOptions request, bool stream)
    {
        var body = NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true,
            scopedOverrides: new HashSet<string> { "reasoning_effort" });
        if (stream)
        {
            var options = body.TryGetValue("stream_options", out var existing) ? JsonObject.Create(existing) ?? new() : new JsonObject();
            options["include_usage"] = true;
            NativeMediaOptions.Set(body, "stream_options", options);
        }
        // The compatibility bridge represents inline videos and linked PDFs as file_data.
        // Keep already-native blocks, file IDs, and parallel tool history intact.
        if (request.Messages.Any(m => m.Content.Parts?.OfType<ChatMessageFilePart>().Any() == true))
        {
            var turns = JsonArray.Create(body["messages"])!;
            foreach (var turn in turns)
                if (turn?["content"] is JsonArray parts)
                    foreach (var part in parts.OfType<JsonObject>())
                        if (part["type"]?.ToString() == "file" && part["file"] is JsonObject file && file["file_data"]?.ToString() is { } data)
                        {
                            if (data.StartsWith("data:video/", StringComparison.OrdinalIgnoreCase))
                            {
                                part.Remove("file");
                                part["type"] = "video_url";
                                part["video_url"] = new JsonObject { ["url"] = data };
                            }
                            else if (data.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                            {
                                file.Remove("file_data");
                                file["file_url"] = data;
                            }
                        }
            NativeMediaOptions.Set(body, "messages", turns);
        }
        return body;
    }

    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Model is Research or Ocr) return await RunTaskAsync(request, headers, ct);
        var result = await base.CompleteChatAsync(request, headers, ct);
        result.MetadataExtensions = ReportedProviderCost.Attach(result.MetadataExtensions, Billed(result.Usage));
        return result;
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (request.Model is Research or Ocr)
        {
            yield return NativeTextTask.Completed(await RunTaskAsync(request, headers, ct));
            yield break;
        }
        using var client = CreateClient();
        PrepareCompatibleRequest(request);
        using var outbound = NativeHttp.Post(ChatEndpointPath, BuildCompatiblePayload(request, true), ChatAuth(), headers, Json, "text/event-stream");
        using var response = await NativeHttp.SendAsync(client, outbound, ct, errorCode: Code);
        if (response.Content.Headers.ContentType?.MediaType != "text/event-stream") throw new HttpRequestException("Expected a WayMore event stream.");
        await foreach (var (name, data) in NativeHttp.ReadNamedSseAsync(response, ct))
        {
            if (data == "[DONE]") yield break;
            if (name == "reasoning_effort")
            {
                yield return new() { AdditionalProperties = new() { [name] = JsonSerializer.Deserialize<JsonElement>(data, Json) } };
                continue;
            }
            var chunk = JsonSerializer.Deserialize<ChatCompletionUpdate>(data, Json) ?? throw new JsonException("Missing WayMore chunk.");
            chunk.AdditionalProperties = ReportedProviderCost.Chat(chunk.AdditionalProperties, Billed(chunk.Usage));
            yield return chunk;
            if (chunk.AdditionalProperties?.ContainsKey("error") == true) yield break;
        }
        throw new IOException("WayMore stream ended without [DONE].");
    }

    private static decimal? Billed(ChatCompletionUsage? usage)
        => ReportedProviderCost.Amount(usage?.AdditionalProperties?.GetValueOrDefault("cost_usd") ?? default);

    // Messages has no guaranteed billed field. The public rate card uses millions, not individual tokens.
    internal async Task<decimal?> MessageCostAsync(string model, MessagesUsage usage, CancellationToken ct)
    {
        if (ReportedProviderCost.Amount(usage.AdditionalProperties?.GetValueOrDefault("cost_usd") ?? default) is { } billed) return billed;
        if (usage.InputTokens is not >= 0 || usage.OutputTokens is not >= 0 || usage.CacheReadInputTokens < 0
            || usage.CacheCreationInputTokens is not (null or 0) || usage.ServerToolUse is not null) return null;
        using var lookup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lookup.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            using var client = CreateClient();
            var card = await NativeHttp.GetAsync<JsonElement>(client, "pricing", _ => { }, lookup.Token);
            if (String(card, "unit") != "per_1m_tokens" || String(card, "currency") != "USD") return null;
            var row = Array(Property(card, "data")).FirstOrDefault(x => String(x, "model") == model);
            if (String(row, "currency") is not (null or "USD")) return null;
            var input = ReportedProviderCost.Amount(Property(row, "input_per_1m"));
            var output = ReportedProviderCost.Amount(Property(row, "output_per_1m"));
            var cached = Property(row, "cached_input_per_1m");
            var read = usage.CacheReadInputTokens ?? 0;
            var rate = read == 0 || cached.ValueKind == JsonValueKind.Null ? input : ReportedProviderCost.Amount(cached);
            return (usage.InputTokens * input + read * rate + usage.OutputTokens * output) / 1_000_000m;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or IOException or OperationCanceledException or OverflowException or ProviderRequestException)
        {
            return null;
        }
    }
}
