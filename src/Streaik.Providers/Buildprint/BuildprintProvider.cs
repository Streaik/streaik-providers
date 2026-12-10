using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Buildprint;

public static class BuildprintRegistration
{
    public static IServiceCollection AddBuildprint(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, BuildprintProvider.Id, "https://api.buildprint.ai/api/v1/");
        return services.AddProvider<BuildprintProvider>(BuildprintProvider.Id);
    }
}

internal sealed class BuildprintProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "buildprint";
    internal const string ReceiptPrefix = "bp_";
    private const string Start = "agents/start";
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase) { "model", "stream" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        yield return new() { Id = Start, Name = "Buildprint Start Agent", Description = "Start an agent with the native appId.",
            Type = "chat", OwnedBy = "Buildprint", Tags = ["agent"] };
        if (credentials.GetApiKey(Id) is not { Length: > 0 } key || string.IsNullOrWhiteSpace(key)) yield break;

        using var client = clients.CreateClient(Id);
        string? cursor = null;
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var pageNumber = 0; pageNumber < 100; pageNumber++)
        {
            var path = "agents?limit=100" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor));
            var page = await NativeHttp.GetAsync<JsonElement>(client, path, headers => headers.Authorization = new("Bearer", key), ct);
            var agents = Property(page, "items");
            if (agents.ValueKind != JsonValueKind.Array) throw new JsonException("Buildprint agent list is missing its items array.");
            foreach (var agent in Array(agents))
                if (String(agent, "id") is { } id && IsAgentId(id) && seen.Add(id))
                    yield return new() { Id = id, Name = String(agent, "title") ?? id, Type = "chat", OwnedBy = "Buildprint", Tags = ["agent"] };
            if (Property(page, "isDone").ValueKind == JsonValueKind.True) yield break;
            cursor = String(page, "cursor");
            if (string.IsNullOrWhiteSpace(cursor) || !cursors.Add(cursor)) throw new JsonException("Buildprint returned a missing or repeated agent cursor.");
        }
        throw new JsonException("Buildprint agent pagination exceeded the page limit.");
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (activity, raw) = await ExecuteAsync(request, headers, ct);
        var writer = new AgentResponses(request.Model!, Id);
        writer.Add(activity);
        writer.Add(writer.Message(raw.GetRawText()));
        return writer.Complete(raw);
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        // The entire receipt is returned in one upstream response, not as tokens.
        var (activity, raw) = await ExecuteAsync(request, headers, ct);
        var writer = new AgentResponses(request.Model!, Id);
        yield return writer.Created();
        foreach (var part in writer.Tool(activity)) yield return part;
        var index = writer.NextIndex;
        var text = raw.GetRawText();
        foreach (var part in writer.StartText()) yield return part;
        yield return writer.TextDelta(index, text);
        foreach (var part in writer.EndText(index, text)) yield return part;
        yield return writer.Finished(raw);
    }

    private async Task<(ResponseMcpCallItem Activity, JsonElement Raw)> ExecuteAsync(ResponseRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = RequiredKey(credentials, Id);
        var model = request.Model;
        var start = model == Start;
        if (!start && !IsAgentId(model)) throw new ProviderRequestException("Select a Buildprint agent ID or buildprint/agents/start.");
        var choice = request.ToolChoice is JsonElement { ValueKind: JsonValueKind.String } element ? element.GetString() : request.ToolChoice as string;
        if (request.Tools?.Any() == true || request.ToolChoice is not null && choice is not ("auto" or "none"))
            throw new ProviderRequestException("Buildprint does not accept client tools.", 422);

        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, Controls);
        if (start && (!options.TryGetValue("appId", out var appId) || appId.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(appId.GetString())))
            throw new ProviderRequestException("Buildprint start requires provider metadata appId.");
        var prompt = options.TryGetValue("prompt", out var supplied)
            ? supplied.ValueKind == JsonValueKind.String ? supplied.GetString() : null
            : request.Input?.Items?.OfType<ResponseInputMessage>().Reverse().Where(message => message.Role == ResponseRole.User)
                .Select(message => message.Content.Text ?? string.Join('\n', (message.Content.Parts ?? []).OfType<InputTextPart>().Select(part => part.Text)))
                .FirstOrDefault(text => !string.IsNullOrWhiteSpace(text)) ?? request.Input?.Text;
        if (string.IsNullOrWhiteSpace(prompt)) throw new ProviderRequestException("Buildprint requires a non-empty user prompt.");
        var payload = start ? options : new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        NativeMediaOptions.Set(payload, "prompt", prompt);

        using var client = clients.CreateClient(Id);
        var path = start ? "agents" : $"agents/{Uri.EscapeDataString(model!)}/messages";
        var (raw, _) = await NativeHttp.PostJsonAsync(client, path, payload, h => h.Authorization = new("Bearer", key), headers, Json, ct);
        if (raw.ValueKind != JsonValueKind.Object || start && string.IsNullOrWhiteSpace(String(raw, "agentId")))
            throw new JsonException("Buildprint returned an invalid agent receipt.");
        raw = NativeMediaOptions.SafeResult(AgentWireMetadata.Safe(raw), key);
        var activity = new ResponseMcpCallItem { Id = $"{ReceiptPrefix}{Guid.NewGuid():N}", ServerLabel = Id, Status = "completed",
            Name = start ? "buildprint_start_agent" : "buildprint_send_agent_message", Output = raw,
            Arguments = NativeMediaOptions.SafeResult(AgentWireMetadata.Safe(JsonSerializer.SerializeToElement(payload, Json)), key).GetRawText() };
        return (activity, raw);
    }

    private static bool IsAgentId(string? id) => id is { Length: > 0 and <= 256 } && id is not ("." or "..")
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
}
