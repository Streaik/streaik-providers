using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;

namespace Streaik.Providers.Anthropic;

public sealed partial class AnthropicProvider
{
    public const string ManagedAgentPrefix = "agent/";
    public const string ManagedAgentsWorkspaceHeader = "anthropic-workspace-id";
    private const string ManagedAgentsBeta = "managed-agents-2026-04-01";
    private const string ManagedAgentsVersion = "2026-10-21";
    private const string AgentsPath = "v1/agents";
    private const string EnvironmentsPath = "v1/environments";
    private const string SessionsPath = "v1/sessions";

    public static bool IsManagedAgentId(string? value, string prefix) => value is { Length: <= 128 }
        && value.Length > prefix.Length && value.StartsWith(prefix, StringComparison.Ordinal)
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    private async Task<IReadOnlyList<Model>> ListManagedAgentModelsAsync(IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
    {
        var agents = await ManagedAgentPagesAsync(AgentsPath, headers, ct).ToListAsync(ct);
        if (agents.Count == 0) return [];
        var environments = await ManagedAgentPagesAsync(EnvironmentsPath, headers, ct).ToListAsync(ct);
        var models = new Dictionary<string, Model>(StringComparer.Ordinal);
        foreach (var agent in agents)
        foreach (var environment in environments)
        {
            var agentId = Field(agent, "id");
            var environmentId = Field(environment, "id");
            if (!IsManagedAgentId(agentId, "agent_") || !IsManagedAgentId(environmentId, "env_")
                || Field(agent, "archived_at") is not null || Field(environment, "archived_at") is not null) continue;
            var id = $"{ManagedAgentPrefix}{agentId}/{environmentId}";
            models.TryAdd(id, new Model
            {
                Id = id, Name = $"{Field(agent, "name") ?? agentId} @ {Field(environment, "name") ?? environmentId}",
                Description = Field(agent, "description"), Type = "language", Tags = ["agent", "steering"],
                Created = new[] { ProviderModelJson.ReadCreated(agent), ProviderModelJson.ReadCreated(environment) }.Max()
            });
        }
        return models.Values.ToArray();
    }

    public Task<JsonElement> GetManagedAgentAsync(string agentId, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ManagedJsonAsync($"{AgentsPath}/{ResourceId(agentId, "agent_")}", headers, ct);

    public Task<JsonElement> CreateManagedAgentSessionAsync(JsonElement body, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ManagedJsonAsync(SessionsPath, headers, ct, body);

    public Task<JsonElement> GetManagedAgentSessionAsync(string sessionId, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ManagedJsonAsync($"{SessionsPath}/{ResourceId(sessionId, "sesn_")}", headers, ct);

    public async Task<string> SubmitManagedAgentEventsAsync(string sessionId, IReadOnlyList<JsonElement> events,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var sent = await ManagedJsonAsync($"{SessionsPath}/{ResourceId(sessionId, "sesn_")}/events", headers, ct,
            JsonSerializer.SerializeToElement(new { events }));
        return Array(sent, "data").Select(item => Field(item, "id")).LastOrDefault() is { Length: > 0 } marker ? marker
            : throw new JsonException("Anthropic did not acknowledge the submitted events.");
    }

    private async Task<JsonElement> ManagedJsonAsync(string path, IReadOnlyDictionary<string, string>? headers, CancellationToken ct, JsonElement? body = null)
    {
        using var client = clients.CreateClient(Id);
        var authenticate = ManagedAgentAuth(headers);
        return body is { } json
            ? await NativeHttp.PostAsync<JsonElement, JsonElement>(client, path, json, authenticate, EmptyHeaders, JsonSerializerOptions.Web, ct)
            : await NativeHttp.GetAsync<JsonElement>(client, path, authenticate, ct);
    }

    // A new turn uses the last accepted event as its boundary. The same boundary is
    // used on live delivery and recovery, so neither old idle events nor old tools replay.
    public async IAsyncEnumerable<JsonElement> RunManagedAgentTurnAsync(string sessionId, IReadOnlyList<JsonElement> events,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var path = $"{SessionsPath}/{ResourceId(sessionId, "sesn_")}/events";
        using var turn = CancellationTokenSource.CreateLinkedTokenSource(ct);
        turn.CancelAfter(TimeSpan.FromMinutes(10));
        var token = turn.Token;
        using var client = clients.CreateClient(Id);
        using var live = await TryOpenManagedStreamAsync(client, path, headers, token);
        var marker = await SubmitManagedAgentEventsAsync(sessionId, events, headers, token);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var active = false;
        if (live is not null)
        {
            await using var stream = NativeHttp.ReadSseAsync<JsonElement>(live, JsonSerializerOptions.Web, _ => false, token).GetAsyncEnumerator(token);
            while (await TryReadManagedEventAsync(stream, token))
            {
                var item = stream.Current;
                var id = Field(item, "id");
                if (!active)
                {
                    active = id == marker;
                    continue;
                }
                if (id is not null && !seen.Add(id)) continue;
                yield return item;
                if (IsManagedTurnEnd(item)) yield break;
            }
        }

        // Do not retry the POST after an interrupted stream. Recover persisted events
        // from Anthropic, bounded separately from a healthy long-running SSE response.
        live?.Dispose();
        using var recovery = CancellationTokenSource.CreateLinkedTokenSource(token);
        recovery.CancelAfter(TimeSpan.FromSeconds(30));
        while (true)
        {
            active = false;
            await foreach (var item in ManagedAgentPagesAsync(path, headers, recovery.Token, "order=asc&"))
            {
                var id = Field(item, "id");
                if (!active) { active = id == marker; continue; }
                if (id is not null && !seen.Add(id)) continue;
                yield return item;
                if (IsManagedTurnEnd(item)) yield break;
            }
            await Task.Delay(TimeSpan.FromSeconds(1), recovery.Token);
        }
    }

    private async Task<HttpResponseMessage?> TryOpenManagedStreamAsync(HttpClient client, string path,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var open = CancellationTokenSource.CreateLinkedTokenSource(ct);
        open.CancelAfter(TimeSpan.FromSeconds(10));
        using var request = new HttpRequestMessage(HttpMethod.Get, path + "/stream");
        ManagedAgentAuth(headers)(request.Headers);
        request.Headers.Accept.Add(new("text/event-stream"));
        try { return await NativeHttp.SendAsync(client, request, open.Token); }
        catch (HttpRequestException e) when (e.StatusCode is null or HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed || (int?)e.StatusCode >= 500) { return null; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
    }

    private static async Task<bool> TryReadManagedEventAsync(IAsyncEnumerator<JsonElement> stream, CancellationToken ct)
    {
        try { return await stream.MoveNextAsync(); }
        catch (Exception e) when (!ct.IsCancellationRequested && e is IOException or HttpRequestException or JsonException) { return false; }
    }

    private async IAsyncEnumerable<JsonElement> ManagedAgentPagesAsync(string path, IReadOnlyDictionary<string, string>? headers,
        [EnumeratorCancellation] CancellationToken ct, string query = "")
    {
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? page = null;
        do
        {
            var root = await ManagedJsonAsync($"{path}?{query}limit=100" + (page is null ? "" : $"&page={Uri.EscapeDataString(page)}"), headers, ct);
            if (Optional(root, "data") is { ValueKind: JsonValueKind.Array } data)
                foreach (var item in data.EnumerateArray()) yield return item;
            else throw new JsonException("Anthropic returned an invalid managed agent page.");
            page = Field(root, "next_page");
            if (!string.IsNullOrEmpty(page) && !cursors.Add(page)) throw new JsonException("Repeated Anthropic managed agent cursor.");
        } while (!string.IsNullOrEmpty(page));
    }

    private Action<HttpRequestHeaders> ManagedAgentAuth(IReadOnlyDictionary<string, string>? source)
    {
        var key = RequireKey();
        return headers =>
        {
            Authenticate(headers, key, source?.GetValueOrDefault("anthropic-version") ?? ManagedAgentsVersion);
            var betas = (source?.GetValueOrDefault("anthropic-beta") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            headers.Add("anthropic-beta", string.Join(',', betas.Append(ManagedAgentsBeta).Distinct(StringComparer.Ordinal)));
            if (source?.GetValueOrDefault(ManagedAgentsWorkspaceHeader) is { } workspace)
                headers.Add(ManagedAgentsWorkspaceHeader, workspace);
        };
    }

    private static bool IsManagedTurnEnd(JsonElement item) => Field(item, "type") is "session.status_idle" or "session.status_terminated" or "session.deleted"
        || Field(item, "type") == "session.error" && Field(Optional(Optional(item, "error"), "retry_status"), "type") is "terminal" or "exhausted";

    private static string ResourceId(string value, string prefix) => IsManagedAgentId(value, prefix) ? value
        : throw new ProviderRequestException("Invalid Anthropic managed agent resource ID.");

    private static readonly IReadOnlyDictionary<string, string> EmptyHeaders = new Dictionary<string, string>();
    private static JsonElement Optional(JsonElement item, string name) => item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) ? value : default;
    private static string? Field(JsonElement item, string name) => Optional(item, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    private static IEnumerable<JsonElement> Array(JsonElement item, string name) => Optional(item, name) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray() : [];
}
