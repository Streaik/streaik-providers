using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.HCompany;

public static class HCompanyRegistration
{
    public static IServiceCollection AddHCompany(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, HCompanyProvider.Id, "https://api.hcompany.ai/v1/");
        ProviderServiceCollectionExtensions.AddClient(services, HCompanyProvider.AgentsClient, "https://agp.eu.hcompany.ai/api/v2/");
        return services.AddProvider<HCompanyProvider>(HCompanyProvider.Id, "Idempotency-Key");
    }
}

internal sealed partial class HCompanyProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "hcompany";
    internal const string AgentsClient = "hcompany-agents";
    internal const string SessionTool = "create_hcompany_agent_session";
    internal const string ReceiptPrefix = "hcompany-create-session-";
    internal static bool IsAgent(string? model) => model?.StartsWith("agent/", StringComparison.OrdinalIgnoreCase) == true;
    protected override bool AcceptChatOptionEnvelopes => true;

    protected override object BuildCompatiblePayload(ChatCompletionOptions request, bool stream)
    {
        var overrides = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "response_format" };
        var body = NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true, scopedOverrides: overrides);
        var schema = Schema(body.GetValueOrDefault("response_format"));
        if (schema.ValueKind != JsonValueKind.Undefined)
        {
            body.TryAdd("structured_outputs", Element(new { json = schema }));
            body.Remove("response_format");
        }
        if (body.ContainsKey("structured_outputs") && request.Tools?.Any() == true)
            throw new ProviderRequestException("Holo structured outputs cannot be combined with function tools.", 422);
        return body;
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var agents = CreateClient(AgentsClient);
        var holo = ReadCatalogAsync(() => FetchModelsAsync(key, ct), "data");
        var agentPage = ReadCatalogAsync(() => AgentsAsync(agents, "agents?page=1&size=1000&sort=agent_name", key, ct), "items");
        var (raw, holoError) = await holo;
        var (page, agentError) = await agentPage;
        if (holoError is not null && agentError is not null)
            throw new AggregateException("Neither HCompany catalog could be retrieved.", holoError, agentError);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in Array(Property(raw, "data")))
        {
            if (String(row, "id") is not { Length: > 0 } id || IsAgent(id) || !seen.Add(id) || Property(row, "is_active").ValueKind == JsonValueKind.False) continue;
            yield return new() { Id = id, Name = String(row, "name") ?? id, Type = "language", OwnedBy = "HCompany",
                Description = String(row, "description"), ContextWindow = ReadContextWindow(row), MaxTokens = Positive(row, "max_output_length"),
                Created = ProviderModelJson.ReadCreated(row), Pricing = Pricing(row) };
        }
        for (var index = 1; page.ValueKind == JsonValueKind.Object && index <= 100; index++)
        {
            var count = 0;
            var added = 0;
            foreach (var row in Array(Property(page, "items")))
            {
                count++;
                if (String(row, "name") is not { Length: > 0 } name || !seen.Add("agent/" + name)) continue;
                added++;
                yield return new() { Id = "agent/" + name, Name = name, Description = String(row, "description"),
                    Type = "language", OwnedBy = "HCompany", Tags = ["agent"] };
            }
            if (count < 1000 || added == 0 || Positive(page, "total") is { } total && index * 1000 >= total) break;
            (page, _) = await ReadCatalogAsync(() => AgentsAsync(agents, $"agents?page={index + 1}&size=1000&sort=agent_name", key, ct), "items");
        }
    }

    private static async Task<(JsonElement Body, Exception? Error)> ReadCatalogAsync(Func<Task<JsonElement>> read, string field)
    {
        try
        {
            var body = await read();
            if (Property(body, field).ValueKind != JsonValueKind.Array) throw new JsonException($"Missing HCompany catalog field '{field}'.");
            return (body, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException) { return (default, ex); }
    }

    private static int? Positive(JsonElement obj, string name)
        => Property(obj, name) is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out var n) && n > 0 ? n : null;

    protected override ModelPricing? Pricing(JsonElement row)
    {
        var price = Property(row, "pricing");
        var mapped = ProviderPrices.ReadPair(price, "prompt", "completion");
        if (mapped is not null && ProviderPrices.TokenPrice(Property(price, "input_cache_read")) is >= 0 and var cached)
            mapped.InputCacheRead = cached;
        return mapped;
    }

    private static JsonElement Schema(JsonElement format) => String(format, "type") == "json_schema"
        ? Property(Property(format, "json_schema").ValueKind == JsonValueKind.Object ? Property(format, "json_schema") : format, "schema") : default;
    private static JsonElement Element<T>(T value) => JsonSerializer.SerializeToElement(value, Json);
    private static JsonElement Safe(JsonElement value, string key)
        => NativeMediaOptions.SafeMediaResult(AgentWireMetadata.Safe(value), key, SignedAssets(value));

    private static IEnumerable<string> SignedAssets(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var field in value.EnumerateObject())
            {
                if (field.Name is "download_url" or "signed_url" or "presigned_url" && field.Value.ValueKind == JsonValueKind.String
                    && Uri.TryCreate(field.Value.GetString(), UriKind.Absolute, out var url) && url.Scheme is "https" or "http")
                    yield return field.Value.GetString()!;
                else foreach (var found in SignedAssets(field.Value)) yield return found;
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray())
                foreach (var found in SignedAssets(item)) yield return found;
        else if (value.ValueKind == JsonValueKind.String && Uri.TryCreate(value.GetString(), UriKind.Absolute, out var url)
            && url.Scheme is "https" or "http" && url.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Select(param => param.Split('=', 2)[0]).Any(name => name.Equals("sig", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("signature", StringComparison.OrdinalIgnoreCase) || name.StartsWith("X-Amz-", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("X-Goog-", StringComparison.OrdinalIgnoreCase)))
            yield return value.GetString()!;
    }
}
