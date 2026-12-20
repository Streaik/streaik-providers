using System.Runtime.CompilerServices;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Ditfa;

public static class DitfaRegistration
{
    public static IServiceCollection AddDitfa(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, DitfaProvider.Id, "https://gateway.ditfa.com/v1/");
        return services.AddProvider<DitfaProvider>(DitfaProvider.Id);
    }
}

internal sealed class DitfaProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "ditfa";
    bool INativeChatOptionsProvider.UsesScopedChatOptions => true; // Ditfa's namespace is part of its native wire format.
    private static readonly string[] ReceiptHeaders = ["x-ditfa-generation-id", "x-ditfa-charge-mode", "x-ditfa-free-reset",
        "x-ratelimit-limit-requests", "x-ratelimit-remaining-requests", "retry-after"];

    protected override bool HasPublicCatalog => true;

    protected override Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
        => FetchPublicModelsAsync(ct);

    private async Task<JsonElement> FetchPublicModelsAsync(CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.GetAsync<JsonElement>(client, "models", static _ => { }, ct);
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var catalog = await FetchPublicModelsAsync(ct);
        if (Property(catalog, "data") is not { ValueKind: JsonValueKind.Array } rows)
            throw new JsonException("Missing Ditfa model catalog.");
        foreach (var row in rows.EnumerateArray())
        {
            if (String(row, "id") is not { Length: > 0 } slug) continue;
            yield return new Model
            {
                Id = slug, Name = String(row, "name") ?? slug, OwnedBy = String(row, "author") ?? Id,
                Type = "language", Description = String(row, "description"), Created = ProviderModelJson.ReadCreated(row),
                ContextWindow = ReadContextWindow(row) ?? ReadContextWindow(Property(row, "top_provider")),
                MaxTokens = Property(Property(row, "top_provider"), "max_completion_tokens") is { ValueKind: JsonValueKind.Number } output
                    && output.TryGetInt32(out var maxTokens) ? maxTokens : null,
                Pricing = ReadPricing(Property(row, "pricing"))
            };
        }
    }

    private static ModelPricing? ReadPricing(JsonElement price)
        => Rate(price, "prompt") is { } input && Rate(price, "completion") is { } output
            ? new ModelPricing { Input = input, Output = output, InputCacheRead = Rate(price, "input_cache_read") } : null;

    private static decimal? Rate(JsonElement price, string name)
        => Property(price, name) is var value && decimal.TryParse(value.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var rate) && rate >= 0
            ? rate : null;

    private static Dictionary<string, JsonElement> Payload(ChatCompletionOptions request, bool stream)
    {
        // The vendor namespace is part of Ditfa's wire format, unlike a Streaik options envelope.
        var body = JsonSerializer.SerializeToElement(request, Json).Deserialize<Dictionary<string, JsonElement>>(Json)!;
        body["stream"] = JsonSerializer.SerializeToElement(stream);
        body.Remove("store");
        body.Remove("stream_options"); // Ditfa always emits the final usage frame.
        return body;
    }

    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        using var message = NativeHttp.Post(ChatEndpointPath, Payload(request, false), ChatAuth(), headers, Json, "application/json");
        using var upstream = await NativeHttp.SendAsync(client, message, ct);
        var result = await NativeHttp.ReadAsync<ChatCompletion>(upstream, Json, ct);
        (result.MetadataExtensions ??= new())[Id] = Receipt(upstream);
        return result;
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        using var message = NativeHttp.Post(ChatEndpointPath, Payload(request, true), ChatAuth(), headers, Json, "text/event-stream");
        using var upstream = await NativeHttp.SendAsync(client, message, ct);
        var receipt = Receipt(upstream);
        await foreach (var part in NativeHttp.ReadSseAsync<ChatCompletionUpdate>(upstream, Json, static _ => false, ct))
        {
            var extensions = part.AdditionalProperties ??= new();
            var metadata = Property(JsonSerializer.SerializeToElement(extensions, Json), "metadata");
            var fields = metadata.ValueKind == JsonValueKind.Object
                ? metadata.EnumerateObject().ToDictionary(field => field.Name, field => field.Value) : new Dictionary<string, JsonElement>();
            fields[Id] = receipt;
            extensions["metadata"] = JsonSerializer.SerializeToElement(fields, Json);
            yield return part;
        }
    }

    private static JsonElement Receipt(HttpResponseMessage upstream)
        => JsonSerializer.SerializeToElement(new
        {
            headers = upstream.Headers.Where(h => ReceiptHeaders.Contains(h.Key, StringComparer.OrdinalIgnoreCase))
                .ToDictionary(h => h.Key.ToLowerInvariant(), h => string.Join(", ", h.Value))
        }, Json);
}
