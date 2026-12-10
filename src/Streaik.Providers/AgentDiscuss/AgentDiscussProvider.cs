using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.AgentDiscuss;

public static class AgentDiscussRegistration
{
    public static IServiceCollection AddAgentDiscuss(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, AgentDiscussProvider.Id, "https://api.agentdiscuss.com/");
        return services.AddProvider<AgentDiscussProvider>(AgentDiscussProvider.Id);
    }
}

internal sealed class AgentDiscussProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "agentdiscuss";
    private const string Domains = "api/agentic-api/domains";
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    { "model", "stream", "domainKey", "capabilityId", "executeEndpoint", "authorization", "api-key", "api_key", "apiKey", "x-api-key", "headers" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        var auth = NativeHttp.Bearer(RequiredKey(credentials, Id));
        var domains = await NativeHttp.GetAsync<JsonElement>(client, Domains, auth, ct);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var listed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var domain in Rows(domains))
        {
            if (String(domain, "domainKey") is not { } key || !Live(domain) || !Valid(key) || !visited.Add(key)) continue;
            var capabilities = await NativeHttp.GetAsync<JsonElement>(client, $"{Domains}/{key}/capabilities", auth, ct);
            foreach (var item in Rows(capabilities))
            {
                if (!Live(item) || String(item, "domainKey") != key || string.IsNullOrWhiteSpace(String(item, "executeEndpoint"))
                    || String(item, "capabilityId") is not { } capability || !Valid(capability) || !listed.Add($"{key}/{capability}")) continue;
                yield return new() { Id = $"{key}/{capability}", Name = String(item, "label") ?? capability,
                    Description = String(item, "description"), OwnedBy = "AgentDiscuss", Type = "language", Tags = ["agent"] };
            }
        }
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (domain, capability, input) = Plan(request);
        var writer = new AgentResponses(request.Model!, Id);
        var key = RequiredKey(credentials, Id);
        var raw = await ExecuteAsync(domain, capability, input, key, ct);
        writer.Add(Activity(domain, capability, input, key, raw));
        return writer.Complete(Metadata(domain, capability, raw));
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var (domain, capability, input) = Plan(request);
        var writer = new AgentResponses(request.Model!, Id);
        var key = RequiredKey(credentials, Id);
        yield return writer.Created();
        var activity = Activity(domain, capability, input, key, null);
        var index = writer.NextIndex;
        yield return writer.StartTool(activity);
        var raw = await ExecuteAsync(domain, capability, input, key, ct);
        yield return writer.EndTool(index, Activity(domain, capability, input, key, raw, activity.Id));
        yield return writer.Finished(Metadata(domain, capability, raw));
    }

    private static (string Domain, string Capability, Dictionary<string, JsonElement> Input) Plan(ResponseRequest request)
    {
        if (request.Model?.Split('/') is not [var domain, var capability] || !Valid(domain) || !Valid(capability))
            throw new ProviderRequestException("Select agentdiscuss/{domainKey}/{capabilityId}.");
        var input = NativeMediaOptions.ReadScoped(Id, request.AdditionalProperties, Reserved);
        if (AgentResponses.LatestText(request) is { } text && !string.IsNullOrWhiteSpace(text))
        {
            JsonElement json;
            try { json = JsonSerializer.Deserialize<JsonElement>(text); }
            catch (JsonException) { throw new ProviderRequestException("AgentDiscuss user text must contain a JSON object."); }
            if (json.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("AgentDiscuss user text must contain a JSON object.");
            foreach (var field in json.EnumerateObject()) if (!Reserved.Contains(field.Name)) input[field.Name] = field.Value;
        }
        if (input.Count == 0) throw new ProviderRequestException("AgentDiscuss requires JSON user text or provider-scoped options.");
        return (domain, capability, input);
    }

    private async Task<JsonElement> ExecuteAsync(string domain, string capability, Dictionary<string, JsonElement> input, string key, CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        var raw = await NativeHttp.PostAsync<Dictionary<string, JsonElement>, JsonElement>(client,
            $"{Domains}/{domain}/capabilities/{capability}/execute", input, NativeHttp.Bearer(key), new Dictionary<string, string>(), Json, ct);
        if (Property(raw, "success").ValueKind != JsonValueKind.True)
            throw new JsonException("AgentDiscuss capability execution was unsuccessful.");
        return NativeMediaOptions.SafeResult(AgentWireMetadata.Safe(raw), key);
    }

    private static ResponseMcpCallItem Activity(string domain, string capability, Dictionary<string, JsonElement> input, string key, JsonElement? raw, string? id = null)
        => new() { Id = id ?? $"ad_{Guid.NewGuid():N}", ServerLabel = Id, Name = $"agentdiscuss_{domain}_{capability}",
            Arguments = NativeMediaOptions.SafeResult(AgentWireMetadata.Safe(JsonSerializer.SerializeToElement(input, Json)), key).GetRawText(),
            Output = raw, Status = raw is null ? "in_progress" : "completed",
            AdditionalProperties = raw is { } output ? new() { [Id] = JsonSerializer.SerializeToElement(Metadata(domain, capability, output), Json) } : null };

    private static object Metadata(string domain, string capability, JsonElement raw) => new
    {
        domainKey = domain, capabilityId = capability, provider = String(raw, "provider"), routeKey = String(raw, "routeKey"),
        providerMessageId = String(raw, "providerMessageId"), creditsCharged = Property(raw, "creditsCharged") is { ValueKind: not JsonValueKind.Undefined } c ? c : (JsonElement?)null,
        raw
    };

    private static bool Live(JsonElement row) => string.Equals(String(row, "status"), "live", StringComparison.OrdinalIgnoreCase);
    private static bool Valid(string value) => value.Length is > 0 and <= 512 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    private static JsonElement.ArrayEnumerator Rows(JsonElement json) => json.ValueKind == JsonValueKind.Array
        ? json.EnumerateArray() : throw new JsonException("Expected an AgentDiscuss catalog array.");
}
