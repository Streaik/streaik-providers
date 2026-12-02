using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;

namespace Streaik.Providers.OpenAI;

public sealed partial class OpenAIProvider
{
    public const string ManagedAgentPrefix = "agent/";
    public const string ProjectHeader = "OpenAI-Project";
    public const string OrganizationHeader = "OpenAI-Organization";
    private const string AgentsPath = "v1/agents";
    private const string SessionsPath = AgentsPath + "/sessions";
    private static readonly JsonSerializerOptions AgentJson = JsonSerializerOptions.Web;

    public static bool IsManagedAgentIdentifier(string? value) => value is { Length: > 0 and <= 256 }
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    private async IAsyncEnumerable<Model> ListManagedAgentModelsAsync(HttpClient client, string key,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var agent in ListAgentsAsync(client, key, headers, optional: true, ct))
        {
            var id = AgentString(agent, "id");
            if (!IsManagedAgentIdentifier(id) || !ids.Add(id!)) continue;
            var created = AgentProperty(agent, "created_at");
            yield return new Model
            {
                Id = ManagedAgentPrefix + id,
                Name = AgentString(agent, "name") is { Length: > 0 } name ? name : id!,
                Description = AgentString(agent, "description") ?? "OpenAI managed agent",
                Created = created.ValueKind == JsonValueKind.Number && created.TryGetInt64(out var epoch) ? epoch : null,
                OwnedBy = Id, Type = "language", Tags = ["agent", "steering"]
            };
        }
    }

    private static async IAsyncEnumerable<JsonElement> ListAgentsAsync(HttpClient client, string key,
        IReadOnlyDictionary<string, string> headers, bool optional, [EnumeratorCancellation] CancellationToken ct)
    {
        string? after = null;
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        do
        {
            using var request = AgentRequest(HttpMethod.Get, AgentsPath + "?order=desc&limit=100"
                + (after is null ? "" : "&after=" + Uri.EscapeDataString(after)), key, headers);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            // Agents beta permissions are independent of ordinary model permissions.
            if (optional && response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound
                or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented) yield break;
            response.EnsureSuccessStatusCode();
            var page = await NativeHttp.ReadAsync<JsonElement>(response, AgentJson, ct);
            if (AgentProperty(page, "data") is not { ValueKind: JsonValueKind.Array } data) yield break;
            foreach (var agent in data.EnumerateArray()) yield return agent;
            after = AgentProperty(page, "has_more").ValueKind == JsonValueKind.True ? AgentString(page, "last_id") : null;
        } while (after is { Length: > 0 } && cursors.Add(after));
    }

    public async Task<JsonElement> GetManagedAgentAsync(string id, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        // Use the same discovery endpoint as AIHappey to read saved configuration for session overrides.
        await foreach (var agent in ListAgentsAsync(client, RequireKey(), headers, optional: false, ct))
            if (AgentString(agent, "id") == id) return agent;
        throw new HttpRequestException("OpenAI agent definition was not found.", null, HttpStatusCode.NotFound);
    }

    public Task<JsonElement> GetManagedAgentSessionAsync(string id, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => GetAgentResourceAsync(SessionsPath + "/" + AgentPathSegment(id), headers, ct);

    public IAsyncEnumerable<JsonElement> CreateManagedAgentSessionAsync(JsonElement body, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ReadAgentEventsAsync(HttpMethod.Post, SessionsPath, body, null, headers, ct);

    public IAsyncEnumerable<JsonElement> ContinueManagedAgentSessionAsync(string id, JsonElement body, string idempotencyKey,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ReadAgentEventsAsync(HttpMethod.Get, SessionsPath + "/" + AgentPathSegment(id) + "/events", body, idempotencyKey, headers, ct);

    public async Task SubmitManagedAgentEventsAsync(string id, JsonElement body, string idempotencyKey,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        using var submit = AgentRequest(HttpMethod.Post, SessionsPath + "/" + AgentPathSegment(id) + "/events", RequireKey(), headers);
        submit.Headers.Add("Idempotency-Key", idempotencyKey);
        submit.Content = JsonContent.Create(body, options: AgentJson);
        using var accepted = await SendAgentRequestAsync(client, submit, ct);
    }

    private async Task<JsonElement> GetAgentResourceAsync(string path, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        using var request = AgentRequest(HttpMethod.Get, path, RequireKey(), headers);
        using var response = await SendAgentRequestAsync(client, request, ct);
        return await NativeHttp.ReadAsync<JsonElement>(response, AgentJson, ct);
    }

    private async IAsyncEnumerable<JsonElement> ReadAgentEventsAsync(HttpMethod method, string path, JsonElement body, string? idempotencyKey,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        var key = RequireKey();
        using var request = AgentRequest(method, path, key, headers, "text/event-stream");
        if (method == HttpMethod.Post) request.Content = JsonContent.Create(body, options: AgentJson);
        using var response = await SendAgentRequestAsync(client, request, ct);
        if (response.Content.Headers.ContentType?.MediaType != "text/event-stream")
            throw new HttpRequestException("Expected an OpenAI Agents event stream.");
        if (method == HttpMethod.Get)
        {
            // Attach the live subscriber before sending input so a fast turn cannot be missed.
            using var submit = AgentRequest(HttpMethod.Post, path, key, headers);
            submit.Headers.Add("Idempotency-Key", idempotencyKey!);
            submit.Content = JsonContent.Create(body, options: AgentJson);
            using var accepted = await SendAgentRequestAsync(client, submit, ct);
        }
        await foreach (var item in NativeHttp.ReadSseAsync<JsonElement>(response, AgentJson, _ => false, ct)) yield return item;
    }

    private static async Task<HttpResponseMessage> SendAgentRequestAsync(HttpClient client, HttpRequestMessage request, CancellationToken ct)
    {
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.IsSuccessStatusCode) return response;
        // Do not ingest upstream diagnostics that may contain submitted values.
        using (response) response.EnsureSuccessStatusCode();
        throw new HttpRequestException("OpenAI Agents request failed.");
    }

    private static HttpRequestMessage AgentRequest(HttpMethod method, string path, string key,
        IReadOnlyDictionary<string, string> headers, string accept = "application/json")
    {
        var request = new HttpRequestMessage(method, path);
        Authenticate(request.Headers, key);
        request.Headers.Accept.ParseAdd(accept);
        request.Headers.Add("OpenAI-Beta", "agents=v1");
        foreach (var name in new[] { ProjectHeader, OrganizationHeader, "X-Client-Request-Id" })
            if (headers.TryGetValue(name, out var value)) request.Headers.TryAddWithoutValidation(name, value);
        return request;
    }

    private static string AgentPathSegment(string id) => IsManagedAgentIdentifier(id) ? id : throw new ArgumentException("Invalid OpenAI Agents resource ID.");
    private static JsonElement AgentProperty(JsonElement value, string name) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var p) ? p : default;
    private static string? AgentString(JsonElement value, string name) => AgentProperty(value, name) is { ValueKind: JsonValueKind.String } p ? p.GetString() : null;
}
