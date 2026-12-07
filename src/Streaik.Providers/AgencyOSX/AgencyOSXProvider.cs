using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class AgencyOSXServiceCollectionExtensions
{
    public static IServiceCollection AddAgencyOSX(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, AgencyOSXProvider.Id, "https://app.agencyosx.ai/api/v1/");
        return services.AddProvider<AgencyOSXProvider>(AgencyOSXProvider.Id);
    }
}

internal sealed class AgencyOSXProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "agencyosx";
    internal const string ReceiptName = "agencyosx_chat";
    internal const string ReceiptPrefix = "agencyosx-chat-";
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    { "model", "stream", "agentId", "message" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var offset = 0;
        for (var page = 0; page < 100; page++)
        {
            var root = await NativeHttp.GetAsync<JsonElement>(client, $"agents?limit=100&offset={offset.ToString(CultureInfo.InvariantCulture)}",
                NativeHttp.Bearer(key), ct);
            var agents = Property(root, "agents");
            var pagination = Property(root, "pagination");
            var more = Property(pagination, "hasMore");
            if (agents.ValueKind != JsonValueKind.Array || more.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new JsonException("Invalid AgencyOSX agents-list response.");

            foreach (var agent in agents.EnumerateArray())
            {
                var id = String(agent, "id");
                if (!IsAgentId(id)) throw new JsonException("AgencyOSX returned an invalid agent ID.");
                yield return new Model { Id = id!, Name = String(agent, "name") ?? id!, Type = "language", OwnedBy = "AgencyOSX",
                    Description = String(agent, "description") ?? String(agent, "title"), Tags = ["agent"] };
            }

            if (more.ValueKind == JsonValueKind.False) yield break;
            var limit = Int(pagination, "limit");
            if (agents.GetArrayLength() == 0 || Int(pagination, "offset") != offset || limit is null or <= 0 || offset > int.MaxValue - limit.Value)
                throw new JsonException("AgencyOSX agents pagination did not advance.");
            offset += limit.Value;
        }
        throw new JsonException("AgencyOSX agent discovery exceeded the page limit.");
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var turn = await SendTurnAsync(request, headers, ct);
        var events = new AgentResponses(turn.Agent, Id);
        events.Add(turn.Receipt);
        events.Add(events.Message(turn.Text));
        return events.Complete(turn.Raw, turn.Usage);
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        // AgencyOSX returns one JSON reply; project it into the existing Responses event sequence.
        var turn = await SendTurnAsync(request, headers, ct);
        var events = new AgentResponses(turn.Agent, Id);
        yield return events.Created();
        var toolIndex = events.NextIndex;
        yield return events.StartTool(turn.Receipt);
        yield return events.EndTool(toolIndex, turn.Receipt);
        var textIndex = events.NextIndex;
        foreach (var part in events.StartText()) yield return part;
        if (turn.Text.Length > 0) yield return events.TextDelta(textIndex, turn.Text);
        foreach (var part in events.EndText(textIndex, turn.Text)) yield return part;
        yield return events.Finished(turn.Raw, turn.Usage);
    }

    private async Task<Turn> SendTurnAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var agent = request.Model;
        if (!IsAgentId(agent)) throw new ProviderRequestException("AgencyOSX requires a model in the form agencyosx/{agentId}.");
        var text = AgentResponses.LatestText(request);
        if (string.IsNullOrWhiteSpace(text)) throw new ProviderRequestException("AgencyOSX requires a latest user text message.");
        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, Reserved);
        var suppliedChat = options.Keys.LastOrDefault(name => name.Equals("chatId", StringComparison.OrdinalIgnoreCase));
        if (suppliedChat is not null) NativeMediaOptions.Set(options, "chatId", options[suppliedChat]);
        else if (FindChatId(request, agent!) is { } previous) NativeMediaOptions.Set(options, "chatId", previous);
        NativeMediaOptions.Set(options, "agentId", agent);
        NativeMediaOptions.Set(options, "message", text);

        using var client = clients.CreateClient(Id);
        var key = RequiredKey(credentials, Id);
        var raw = await NativeHttp.PostAsync<Dictionary<string, JsonElement>, JsonElement>(client, "chat", options,
            NativeHttp.Bearer(key), headers, Json, ct);
        var reply = String(raw, "response") ?? throw new JsonException("AgencyOSX reply is missing response text.");
        if (String(raw, "chatId") is not { } chatId || string.IsNullOrWhiteSpace(chatId))
            throw new JsonException("AgencyOSX reply is missing a chat ID.");
        var safe = NativeMediaOptions.SafeResult(raw, key);
        var receipt = safe.EnumerateObject().ToDictionary(property => property.Name, property => property.Value, StringComparer.Ordinal);
        NativeMediaOptions.Set(receipt, "streaikAgentId", agent);
        var usage = Property(safe, "usage");
        return new(agent!, reply, safe, usage.ValueKind == JsonValueKind.Object ? new ResponseUsage
        {
            InputTokens = Int(usage, "input_tokens") ?? Int(usage, "prompt_tokens"),
            OutputTokens = Int(usage, "output_tokens") ?? Int(usage, "completion_tokens"),
            TotalTokens = Int(usage, "total_tokens")
        } : null, new ResponseMcpCallItem
        {
            Id = ReceiptPrefix + Guid.NewGuid().ToString("N"), Name = ReceiptName, ServerLabel = Id, Status = "completed",
            Arguments = JsonSerializer.Serialize(new { agentId = agent, message = text }, Json),
            Output = JsonSerializer.SerializeToElement(receipt, Json)
        });
    }

    private static string? FindChatId(ResponseRequest request, string agent)
    {
        foreach (var item in request.Input?.Items?.Reverse() ?? [])
        {
            var raw = item switch
            {
                ResponseMcpCallItem { ServerLabel: Id, Name: ReceiptName, Error: null, Output: { } receipt } => receipt,
                ResponseFunctionCallOutputItem { CallId: { } id, Output: { } output } when id.StartsWith(ReceiptPrefix, StringComparison.Ordinal)
                    => ParseReceipt(JsonSerializer.SerializeToElement(output, Json)),
                _ => default
            };
            if (String(raw, "chatId") is not { Length: > 0 } chatId) continue;
            if ((String(raw, "streaikAgentId") ?? String(Property(raw, "agent"), "id")) is { } previous && previous != agent)
                throw new ProviderRequestException("AgencyOSX conversation belongs to a different agent. Start a new conversation when switching agents.");
            return chatId;
        }
        return null;
    }

    private static JsonElement ParseReceipt(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String) return value;
        try { return JsonSerializer.Deserialize<JsonElement>(value.GetString()!, Json); }
        catch (JsonException) { return default; }
    }

    private static bool IsAgentId(string? id) => !string.IsNullOrWhiteSpace(id) && !id.Contains('/');
    private static int? Int(JsonElement value, string key) => Property(value, key) is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out var result)
        ? result : null;

    private sealed record Turn(string Agent, string Text, JsonElement Raw, ResponseUsage? Usage, ResponseMcpCallItem Receipt);
}
