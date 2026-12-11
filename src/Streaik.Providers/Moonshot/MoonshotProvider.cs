using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed class MoonshotProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleTextProvider(clients, credentials, Id, "/anthropic/v1/messages")
{
    internal const string Id = "moonshot";
    internal const string AgentPrefix = "agent/";
    private const string Version = "2026-09-01-beta";

    protected override ModelPricing? Pricing(JsonElement model)
        => Property(model, "pricing") is { ValueKind: JsonValueKind.Object } pricing
            && Property(pricing, "input").ValueKind is JsonValueKind.Number or JsonValueKind.String
            && Property(pricing, "output").ValueKind is JsonValueKind.Number or JsonValueKind.String
                ? pricing.Deserialize<ModelPricing>(Json) : null;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        await using (var models = base.ListModelsAsync(ct).GetAsyncEnumerator(ct))
            while (await MoveNextOptionalAsync(models, ct))
                if (!models.Current.Id.StartsWith(AgentPrefix, StringComparison.Ordinal)) yield return models.Current;

        var ids = new HashSet<string>(StringComparer.Ordinal);
        await using var agents = ListAsync("agents", optional: true, ct).GetAsyncEnumerator(ct);
        while (await MoveNextOptionalAsync(agents, ct))
        {
            var agent = agents.Current;
            if (String(agent, "id") is not { Length: > 0 } id || !ids.Add(id) || String(agent, "archived_at") is not null) continue;
            yield return new Model
            {
                Id = AgentPrefix + id, Name = String(agent, "name") ?? id, Type = "language", OwnedBy = Id,
                Description = String(agent, "description") ?? "Kimi Hosted Agent", Created = ProviderModelJson.ReadCreated(agent), Tags = ["agent"]
            };
        }
    }

    private static async Task<bool> MoveNextOptionalAsync<T>(IAsyncEnumerator<T> items, CancellationToken ct)
    {
        try { return await items.MoveNextAsync(); }
        catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or IOException or JsonException or OperationCanceledException)
        { return false; } // Hosted Agents may not be enabled for an inference key.
    }

    internal IAsyncEnumerable<JsonElement> OfficialEnvironmentsAsync(CancellationToken ct)
        => ListAsync("environments?official_only=true", optional: false, ct);

    private async IAsyncEnumerable<JsonElement> ListAsync(string path, bool optional, [EnumeratorCancellation] CancellationToken ct)
    {
        string? token = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        do
        {
            var page = await SendAsync(HttpMethod.Get, path + (token is null ? "" :
                (path.Contains('?') ? "&" : "?") + "page_token=" + Uri.EscapeDataString(token)), ct);
            if (Property(page, "items") is not { ValueKind: JsonValueKind.Array } items)
                throw new JsonException("Kimi returned an invalid listing.");
            foreach (var item in items.EnumerateArray()) yield return item;
            token = String(page, "next_page_token");
            if (token is { Length: > 0 } && !seen.Add(token))
            {
                if (optional) yield break;
                throw new JsonException("Kimi returned a repeated pagination token.");
            }
        } while (!string.IsNullOrEmpty(token));
    }

    internal Task<JsonElement> GetEnvironmentAsync(string id, CancellationToken ct)
        => SendAsync(HttpMethod.Get, "environments/" + Segment(id), ct);

    internal Task<JsonElement> GetSessionAsync(string id, CancellationToken ct)
        => SendAsync(HttpMethod.Get, SessionPath(id), ct);

    internal Task<JsonElement> CreateSessionAsync(JsonElement body, CancellationToken ct)
        => SendAsync(HttpMethod.Post, "sessions", ct, body);

    internal Task<JsonElement> SendEventsAsync(string id, JsonElement body, CancellationToken ct)
        => SendAsync(HttpMethod.Post, SessionPath(id) + "/events", ct, body);

    internal async IAsyncEnumerable<AgentFrame> StreamEventsAsync(string id, string cursor, bool deltas, [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        using var request = AgentRequest(HttpMethod.Get, SessionPath(id) + "/events/stream?cursor=" + Uri.EscapeDataString(cursor)
            + (deltas ? "&include_deltas=true" : ""), "text/event-stream");
        using var response = await NativeHttp.SendAsync(client, request, ct);
        if (response.Content.Headers.ContentType?.MediaType != "text/event-stream") throw new JsonException("Expected a Kimi session event stream.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        string? name = null, position = null;
        var data = new StringBuilder();
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.StartsWith("event:", StringComparison.Ordinal)) name = Field(line, 6);
            else if (line.StartsWith("id:", StringComparison.Ordinal)) position = Field(line, 3);
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (data.Length + line.Length > 16 * 1024 * 1024) throw new JsonException("Kimi session event is too large.");
                if (data.Length > 0) data.Append('\n');
                data.Append(Field(line, 5));
            }
            else if (line.Length == 0)
            {
                if (data.Length > 0) yield return new(name, position, JsonSerializer.Deserialize<JsonElement>(data.ToString()));
                name = position = null;
                data.Clear();
            }
        }

        static string Field(string line, int start) => line.Length > start && line[start] == ' ' ? line[(start + 1)..] : line[start..];
    }

    internal sealed record AgentFrame(string? Name, string? Cursor, JsonElement Event);

    private async Task<JsonElement> SendAsync(HttpMethod method, string path, CancellationToken ct, JsonElement? body = null)
    {
        using var client = CreateClient();
        using var request = AgentRequest(method, path, "application/json");
        if (body is { } value)
        {
            request.Content = JsonContent.Create(value);
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        }
        using var response = await NativeHttp.SendAsync(client, request, ct);
        return await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
    }

    private HttpRequestMessage AgentRequest(HttpMethod method, string path, string accept)
    {
        var key = ApiKey();
        var request = new HttpRequestMessage(method, path);
        Bearer(key)(request.Headers);
        request.Headers.Accept.ParseAdd(accept);
        request.Headers.Add("kimi-api-version", Version);
        return request;
    }

    private static string SessionPath(string id) => "sessions/" + Segment(id);
    private static string Segment(string id) => id is "." or ".." || string.IsNullOrWhiteSpace(id)
        ? throw new JsonException("Invalid Kimi resource ID.") : Uri.EscapeDataString(id);
}
