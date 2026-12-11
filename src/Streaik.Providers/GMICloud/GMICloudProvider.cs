using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Caching.Memory;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.GMICloud;

public static class GMICloudProviderRegistration
{
    public static IServiceCollection AddGMICloud(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, GMICloudProvider.Id, "https://api.gmi-serving.com/v1/");
        ProviderServiceCollectionExtensions.AddClient(services, GMICloudProvider.Console, "https://console.gmicloud.ai/api/v1/ie/");
        PublicMediaDelivery.AddClient(services, GMICloudProvider.Assets);
        services.AddMemoryCache();
        return services.AddProvider<GMICloudProvider>(GMICloudProvider.Id);
    }
}

internal sealed partial class GMICloudProvider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IVideoProvider
{
    internal const string Id = "gmicloud", Console = Id + "-console", Assets = Id + "-assets";
    private const string Autoroute = "recommendation/autoroute";
    private static readonly string[] Modes = ["cost", "balanced", "quality"];
    private static readonly HashSet<string> RouterControls = new(StringComparer.OrdinalIgnoreCase)
        { "mode", "messages", "model", "stream", "routing_metadata", "store", "stream_options" };

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        var videos = await VideoModelsAsync(ct);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mode in Modes)
        {
            var name = $"autoroute-{mode}";
            seen.Add(name);
            yield return new() { Id = name, Name = $"Autoroute ({mode})", Type = "language", OwnedBy = "GMICloud" };
        }
        foreach (var video in videos)
            if (seen.Add(video)) yield return new() { Id = video, Name = video, Type = "video", OwnedBy = "GMICloud" };
        await foreach (var model in base.ListModelsAsync(ct))
        {
            model.Id = LocalId(model.Id);
            if (!seen.Add(model.Id)) continue;
            if (model.Type is null or "model") model.Type = "language";
            yield return model;
        }
    }

    protected override ModelPricing? Pricing(JsonElement model) => ProviderPrices.ReadPair(Property(model, "pricing"), "input", "output");

    internal async Task<string?> ResolveModelTypeAsync(string model, CancellationToken ct)
        => Mode(model) is null && (await VideoModelsAsync(ct)).Contains(model, StringComparer.OrdinalIgnoreCase) ? "video" : null;

    private async Task<string[]> VideoModelsAsync(CancellationToken ct)
    {
        var key = ApiKey();
        var partition = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        return (await cache.GetOrCreateAsync((Id, "video-models", partition), async entry =>
        {
            var models = await FetchVideoModelsAsync(key, ct);
            entry.AbsoluteExpirationRelativeToNow = models.Length == 0 ? TimeSpan.FromMinutes(1) : TimeSpan.FromMinutes(5);
            return models;
        }))!;
    }

    private async Task<string[]> FetchVideoModelsAsync(string key, CancellationToken ct)
    {
        using var client = CreateClient(Console);
        try
        {
            var body = await NativeHttp.GetAsync<JsonElement>(client, "requestqueue/apikey/models", Bearer(key), ct);
            return Array(body.ValueKind == JsonValueKind.Array ? body : Property(body, "model_ids")).Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => LocalId(item.GetString()!)).Where(id => !string.IsNullOrWhiteSpace(id)).ToArray();
        }
        catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.Unauthorized
            or System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.NotFound)
        {
            // Inference-only keys do not necessarily have access to the request queue.
            return [];
        }
    }

    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (Mode(request.Model) is not { } mode) return await base.CompleteChatAsync(request, headers, ct);
        var key = ApiKey();
        using var client = CreateClient(Console);
        var raw = await NativeHttp.PostAsync<Dictionary<string, JsonElement>, JsonElement>(client, Autoroute,
            RoutePayload(request, mode, false), Bearer(key), headers, Json, ct);
        if (raw.ValueKind != JsonValueKind.Object || Property(raw, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            throw new JsonException("GMICloud returned an invalid autoroute completion.");
        var route = Property(raw, "routing_metadata");
        var selected = String(route, "selected_model") ?? String(raw, "model");
        var model = RoutedModel(selected, request.Model);
        var body = SafeResult(raw, key).EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
        if (Property(raw, "choices").ValueKind != JsonValueKind.Array)
        {
            if (!body.Remove("message", out var message) || message.ValueKind != JsonValueKind.Object)
                throw new JsonException("GMICloud returned no autoroute assistant message.");
            Set(body, "choices", new[] { new { index = 0, message, finish_reason = "stop" } });
        }
        Set(body, "model", model);
        if (!body.ContainsKey("selected_model") && selected is not null) Set(body, "selected_model", selected);
        if (!body.ContainsKey("created")) Set(body, "created", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var complete = JsonSerializer.SerializeToElement(body, Json).Deserialize<ChatCompletion>(Json)
            ?? throw new JsonException("GMICloud returned no autoroute completion.");
        return complete;
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (Mode(request.Model) is not { } mode)
        {
            await foreach (var part in base.StreamChatAsync(request, headers, ct)) yield return part;
            yield break;
        }
        var key = ApiKey();
        using var client = CreateClient(Console);
        using var outbound = NativeHttp.Post(Autoroute, RoutePayload(request, mode, true), Bearer(key), headers, Json, "text/event-stream");
        using var upstream = await NativeHttp.SendAsync(client, outbound, ct);
        ChatCompletionUpdate? last = null;
        JsonElement routing = default;
        var tail = new List<ChatCompletionUpdate>();
        var finished = false;
        var done = false;
        await foreach (var (name, data) in NativeHttp.ReadNamedSseAsync(upstream, ct))
        {
            if (data == "[DONE]") { done = true; break; }
            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement;
            if (name == "error" || Property(root, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                throw new IOException("GMICloud reported an autoroute stream error.");
            if (Property(root, "routing_metadata") is { ValueKind: JsonValueKind.Object } nested) routing = SafeResult(nested, key);
            if (name == "routing_metadata" && Property(root, "choices").ValueKind != JsonValueKind.Array)
            {
                if (Property(root, "routing_metadata").ValueKind != JsonValueKind.Object) routing = SafeResult(root, key);
                continue;
            }
            if (Property(root, "choices") is not { ValueKind: JsonValueKind.Array } choices) continue;
            var chunk = SafeResult(root, key).Deserialize<ChatCompletionUpdate>(Json) ?? throw new JsonException("Invalid GMICloud chunk.");
            chunk.Model = RoutedModel(chunk.Model, request.Model);
            if (chunk.Created == 0) chunk.Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            last = chunk;
            if (choices.EnumerateArray().Any(choice => String(choice, "finish_reason") is { Length: > 0 })) finished = true;
            if (!finished) yield return chunk;
            else if (tail.Count < 32) tail.Add(chunk);
            else throw new IOException("Too many GMICloud terminal events.");
        }
        if (last is null || !finished && !done) throw new IOException("GMICloud did not finish the autoroute stream.");
        var selected = RoutedModel(String(routing, "selected_model") ?? last.Model, request.Model);
        if (tail.Count == 0 && routing.ValueKind != JsonValueKind.Undefined)
            tail.Add(new() { Id = last.Id, Model = selected, Created = last.Created, Choices = [] });
        foreach (var chunk in tail)
        {
            chunk.Model = selected;
            if (routing.ValueKind != JsonValueKind.Undefined) (chunk.AdditionalProperties ??= [])["routing_metadata"] = routing;
            if (!selected.Equals(RoutedModel(null, request.Model), StringComparison.OrdinalIgnoreCase))
                (chunk.AdditionalProperties ??= []).TryAdd("selected_model", JsonSerializer.SerializeToElement(LocalId(selected)));
            yield return chunk;
        }
    }

    private static Dictionary<string, JsonElement> RoutePayload(ChatCompletionOptions request, string mode, bool stream)
    {
        var body = Read(Id, request.AdditionalProperties, RouterControls);
        Set(body, "messages", request.Messages);
        Set(body, "mode", mode);
        Set(body, "stream", stream);
        return body;
    }

    private static string? Mode(string model) => model.ToLowerInvariant() switch
    { "autoroute-cost" => "cost", "autoroute-balanced" => "balanced", "autoroute-quality" => "quality", _ => null };
    private static string LocalId(string model) => model.StartsWith(Id + "/", StringComparison.OrdinalIgnoreCase) ? model[(Id.Length + 1)..] : model;
    private static string RoutedModel(string? selected, string requested) => $"{Id}/{LocalId(string.IsNullOrWhiteSpace(selected) ? requested : selected)}";
}
