using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.OrqAgentRuntime;

public static class OrqAgentRuntimeRegistration
{
    public static IServiceCollection AddOrqAgentRuntime(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, OrqAgentRuntimeProvider.Id, "https://api.orq.ai/v2/");
        return services.AddProvider<OrqAgentRuntimeProvider>(OrqAgentRuntimeProvider.Id);
    }
}

public sealed partial class OrqAgentRuntimeProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, INativeChatOptionsProvider, IChatCompletionsProvider, IResponsesProvider
{
    public const string Id = "orqagentruntime";
    private const string InvokePath = "deployments/invoke";
    public bool UsesScopedChatOptions => true;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { Length: > 0 } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        string? cursor = null;
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        var deployments = new HashSet<string>(StringComparer.Ordinal);
        do
        {
            var query = cursor is null ? "deployments?limit=50" : $"deployments?limit=50&starting_after={Uri.EscapeDataString(cursor)}";
            var page = await NativeHttp.GetAsync<JsonElement>(client, query, h => h.Authorization = new("Bearer", key), ct);
            var rows = Property(page, "data");
            if (rows.ValueKind != JsonValueKind.Array) throw new JsonException("Orq returned an invalid deployment list.");
            foreach (var deployment in rows.EnumerateArray())
            {
                if (String(Property(deployment, "prompt_config"), "model_type")?.ToLowerInvariant() is not ("chat" or "completion" or "vision")
                    || String(deployment, "key") is not { } id || string.IsNullOrWhiteSpace(id) || !deployments.Add(id)) continue;
                yield return new Model { Id = id, Name = id, Type = "language", OwnedBy = "OrqAgentRuntime",
                    Description = String(deployment, "description"), Created = Timestamp(deployment, "created"), Tags = ["agent"] };
            }
            if (Property(page, "has_more").ValueKind != JsonValueKind.True) yield break;
            cursor = String(rows.EnumerateArray().LastOrDefault(), "id");
            if (string.IsNullOrWhiteSpace(cursor) || !cursors.Add(cursor)) throw new JsonException("Orq deployment pagination did not advance.");
        } while (true);
    }

    private async IAsyncEnumerable<Frame> InvokeAsync(Dictionary<string, object?> body, bool stream,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var request = NativeHttp.Post(InvokePath, body, h => h.Authorization = new("Bearer", key), headers, Json,
            stream ? "text/event-stream" : "application/json");
        if (stream) request.Headers.CacheControl = new() { NoCache = true };
        using var response = await NativeHttp.SendAsync(client, request, ct);
        var turn = new Turn();
        if (!stream)
        {
            var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
            yield return turn.Read(raw, key, terminal: true);
            yield break;
        }

        var finished = false;
        await foreach (var (eventName, data) in NativeHttp.ReadNamedSseAsync(response, ct))
        {
            if (data == "[DONE]") yield break;
            var raw = JsonSerializer.Deserialize<JsonElement>(data, Json);
            var frame = turn.Read(raw, key, error: eventName == "error");
            finished |= frame.Terminal || frame.Choices.Any(choice => choice.Finish is not null);
            yield return frame;
            if (frame.Terminal) yield break;
        }
        if (!finished) throw new IOException("Orq ended the stream without a terminal event.");
    }

    private static long? Timestamp(JsonElement element, string name)
        => Property(element, name) is { ValueKind: JsonValueKind.Number } number && number.TryGetInt64(out var seconds) ? seconds
            : DateTimeOffset.TryParse(String(element, name), System.Globalization.CultureInfo.InvariantCulture, out var time) ? time.ToUnixTimeSeconds() : null;
}
