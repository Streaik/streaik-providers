using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class LinkeAIRegistration
{
    public static IServiceCollection AddLinkeAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, LinkeAIProvider.Id, "https://api.vv666.ai/v1/");
        PublicMediaDelivery.AddClient(services, LinkeAIProvider.Assets);
        return services.AddProvider<LinkeAIProvider>(LinkeAIProvider.Id);
    }
}

internal sealed partial class LinkeAIProvider(IHttpClientFactory clients, IProviderCredentials credentials, TimeProvider? clock = null)
    : CompatibleChatProvider(clients, credentials, Id), IResponsesProvider, IMessagesProvider, INativeChatOptionsProvider
{
    internal const string Id = "linkeai";
    internal const string Assets = "linkeai-assets";
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01",
        fixedAnthropicVersion: true, providerOptionsEnvelope: true, observe: Observe);
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string Key, string Model), Offering> details = new();
    protected override bool AcceptChatOptionEnvelopes => true;
    protected override Action<object, HttpResponseMessage> ObserveTextResponse => Observe;

    internal sealed record Offering(JsonElement Native, string Type, bool Chat, bool Responses, bool Messages, bool Gemini)
    {
        internal bool PreferChat => (Chat || Gemini) && String(Native, "api_endpoint") is not ("/v1/messages" or "/v1/responses");
        internal bool GeminiDefault => Gemini && (String(Native, "api_endpoint")?.StartsWith("/v1beta/models/", StringComparison.Ordinal) == true
            || !Chat && !Responses && !Messages);
    }

    private static Offering? Parse(JsonElement row)
    {
        if (Property(row, "available_for_this_key").ValueKind == JsonValueKind.False) return null;
        var type = String(row, "type") switch
        {
            "chat" => "language", "image" => "image", "video" => "video",
            // The Gateway's binary audio output capability also transports generated music.
            "audio" or "music" or "tts" => "speech", _ => null
        };
        if (type is null) return null;
        var endpoints = Property(row, "api_endpoints");
        var paths = endpoints.ValueKind == JsonValueKind.Array
            ? Array(endpoints).Select(x => String(x, "endpoint")).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string?> { String(row, "api_endpoint") };
        bool Has(string path) => type == "language" && paths.Contains(path);
        var gemini = type == "language" && paths.Any(p => p is not null && p.StartsWith("/v1beta/models/", StringComparison.Ordinal)
            && (p.EndsWith(":generateContent", StringComparison.Ordinal) || p.EndsWith(":streamGenerateContent", StringComparison.Ordinal)));
        if (type != "language" && paths.Any(p => !string.IsNullOrEmpty(p)) && !paths.Contains("/v1/media/generate")) return null;
        var offering = new Offering(row, type, Has("/v1/chat/completions"), Has("/v1/responses"), Has("/v1/messages"), gemini);
        return type == "language" && !offering.Chat && !offering.Responses && !offering.Messages && !gemini ? null : offering;
    }

    internal async Task<Offering> ResolveAsync(string model, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(model) || model is "." or "..") throw new ProviderRequestException("Invalid LinkeAI model.");
        var key = ApiKey();
        if (details.TryGetValue((key, model), out var entry)) return entry;
        using var client = CreateClient();
        var row = await NativeHttp.GetAsync<JsonElement>(client, $"skills/models/{Uri.EscapeDataString(model)}", Bearer(key), ct);
        if (String(row, "name") != model || Property(row, "available_for_this_key").ValueKind == JsonValueKind.False)
            throw new ProviderRequestException("LinkeAI model unavailable for this key.", 404);
        if (Parse(row) is not { } found) throw Unsupported();
        return details[(key, model)] = found;
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { Length: > 0 } key) yield break;
        using var client = CreateClient();
        var catalog = await NativeHttp.GetAsync<JsonElement>(client, "skills/models", Bearer(key), ct);
        HashSet<(string, string)> seen = [];
        var voices = false;
        foreach (var row in Array(Property(catalog, "models")))
        {
            if (String(row, "name") is not { Length: > 0 } model || Parse(row) is not { } entry || !seen.Add((model, entry.Type))) continue;
            voices |= String(row, "type") is "audio" or "tts";
            yield return new() { Id = model, Name = String(row, "display_name") ?? model, Type = entry.Type, OwnedBy = Id,
                Description = String(row, "description"), Tags = entry.Type == "video" ? ["video"] : null };
        }
        if (!voices) yield break;
        var list = await NativeHttp.GetAsync<JsonElement>(client, "skills/voices", Bearer(key), ct);
        foreach (var row in Array(Property(list, "voices")))
            if (String(row, "voice_id") is { Length: > 0 } voice && seen.Add((voice, "voice")))
            {
                var models = Array(Property(row, "applicable_models")).Select(x => x.GetString()).OfType<string>().ToArray();
                var description = string.Join(" · ", new[] { models.Length > 0 ? string.Join(", ", models) : String(row, "model"),
                    String(row, "language"), String(row, "status"), String(row, "demo_audio") }.OfType<string>());
                yield return new() { Id = voice, Name = String(row, "name") ?? voice, Type = "voice", OwnedBy = Id,
                    Tags = ["voice"], Description = description };
            }
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!(await ResolveAsync(request.Model!, ct)).Responses) throw Unsupported();
        return await text.CreateResponseAsync(request, headers, ct);
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (!(await ResolveAsync(request.Model!, ct)).Responses) throw Unsupported();
        await foreach (var part in text.StreamResponseAsync(request, headers, ct)) yield return part;
    }

    public async Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!(await ResolveAsync(request.Model, ct)).Messages) throw Unsupported();
        return await text.CreateMessageAsync(request, headers, ct);
    }

    public async IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (!(await ResolveAsync(request.Model, ct)).Messages) throw Unsupported();
        await foreach (var part in text.StreamMessageAsync(request, headers, ct)) yield return part;
    }

    private static ProviderRequestException Unsupported() => new("This LinkeAI model does not advertise the requested capability.", 422);

    private static void Observe(object value, HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("X-Task-Id", out var ids) || ids.FirstOrDefault() is not { Length: > 0 } task) return;
        var info = JsonSerializer.SerializeToElement(new { task_id = task });
        switch (value)
        {
            case ChatCompletion chat: (chat.MetadataExtensions ??= new())[Id] = info; break;
            case ChatCompletionUpdate chunk:
                var fields = chunk.AdditionalProperties ??= new();
                var metadata = fields.GetValueOrDefault("providerMetadata") is { ValueKind: JsonValueKind.Object } prior
                    ? prior.Deserialize<Dictionary<string, JsonElement>>()! : new();
                metadata[Id] = info;
                fields["providerMetadata"] = JsonSerializer.SerializeToElement(metadata);
                break;
            case MessagesResponse message: (message.Metadata ??= new())[Id] = info; break;
            case MessageStreamPart part: (part.Metadata ??= new())[Id] = info; break;
            case ResponseResult result: (result.Metadata ??= new())[Id] = info; break;
            case ResponseCompleted { Response: { } completed }: Observe(completed, response); break;
            case ResponseIncompleteEvent { Response: { } incomplete }: Observe(incomplete, response); break;
            case ResponseFailed { Response: { } failed }: Observe(failed, response); break;
        }
    }
}
