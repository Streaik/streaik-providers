using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class RetellAIRegistration
{
    public static IServiceCollection AddRetellAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, RetellAIProvider.Id, RetellAIProvider.Origin + "/");
        return services.AddProvider<RetellAIProvider>(RetellAIProvider.Id);
    }
}

internal sealed class RetellAIProvider(IHttpClientFactory clients, IProviderCredentials credentials, ISessionAgentReceipts? protection = null)
    : SessionAgentWire(Id, "Retell AI", SessionTool, ReceiptPrefix, clients, credentials, protection), IRealtimeTokenProvider
{
    internal const string Id = "retellai", Origin = "https://api.retellai.com";
    internal const string SessionTool = "retellai_session", ReceiptPrefix = "retellai-session-";
    protected override bool IsSessionModel(string model) => model.StartsWith("chat/", StringComparison.Ordinal) && Identifier(model[5..]);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredKey())) yield break;
        var key = Key();
        using var client = Client();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        var path = "v2/list-agents?limit=1000";
        for (var page = 0; page < 100; page++)
        {
            var result = await NativeHttp.PostAsync<object, JsonElement>(client, path, new { }, NativeHttp.Bearer(key),
                new Dictionary<string, string>(), Json, ct);
            foreach (var item in Array(Property(result, "items")))
            {
                var channel = String(item, "channel");
                var id = String(item, "agent_id");
                if (channel is not ("chat" or "voice") || !Identifier(id) || id!.Contains(key, StringComparison.Ordinal) ||
                    Property(item, "is_suspended").ValueKind == JsonValueKind.True || !ids.Add($"{channel}/{id}")) continue;
                yield return new() { Id = $"{channel}/{id}", Name = Redact(String(item, "agent_name") ?? id, key),
                    OwnedBy = "Retell AI", Type = channel == "voice" ? "audio" : "language",
                    Tags = channel == "voice" ? ["realtime", "agent"] : ["agent"] };
            }
            if (Property(result, "has_more").ValueKind != JsonValueKind.True) yield break;
            if (String(result, "pagination_key") is not { Length: > 0 } cursor || !cursors.Add(cursor))
                throw new JsonException("Invalid Retell AI pagination key.");
            path = "v2/list-agents?limit=1000&pagination_key=" + Uri.EscapeDataString(cursor);
        }
        throw new JsonException("Retell AI agent pagination limit exceeded.");
    }

    public async Task<RealtimeTokenResponse> CreateRealtimeTokenAsync(string model, RealtimeTokenRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => (await CreateWebCallAsync(model, request, headers, ct)).Credential;

    internal async Task<(RealtimeTokenResponse Credential, JsonElement Details)> CreateWebCallAsync(string model, RealtimeTokenRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!model.StartsWith("voice/", StringComparison.Ordinal) || !Identifier(model[6..]))
            throw new ProviderRequestException("Select a Retell AI voice agent.", 422);
        RealtimeOptions.ValidateNativeConfig(request.SessionConfig);
        var body = RealtimeOptions.Read(request, Id);
        body["agent_id"] = model[6..];
        var key = Key();
        using var client = Client();
        var call = await NativeHttp.PostAsync<object, JsonElement>(client, "v3/create-web-call", body, NativeHttp.Bearer(key), headers, Json, ct);
        var token = RealtimeOptions.Required(call, "access_token", key);
        var callId = String(call, "call_id");
        var ice = Property(call, "ice_servers");
        if (!Identifier(callId) || String(call, "transport") != "gateway" || ice.ValueKind != JsonValueKind.Array ||
            Number(call, "expires_at") is not long expiry || expiry <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() ||
            token.Contains(key, StringComparison.Ordinal) || callId!.Contains(key, StringComparison.Ordinal))
            throw new JsonException("Invalid Retell AI web call credential.");
        var servers = Array(ice).Select(server => new { urls = Property(server, "urls"), username = String(server, "username"),
            credential = String(server, "credential") }).ToArray();
        var details = Element(new { call_id = callId, transport = "gateway", ice_servers = servers });
        if (servers.Any(server => !ValidIceUrls(server.urls) || server.username?.Contains(key, StringComparison.Ordinal) == true ||
            server.credential?.Contains(key, StringComparison.Ordinal) == true)) throw new JsonException("Invalid Retell AI ICE configuration.");
        return (new() { Token = token, Url = Origin, ExpiresAt = expiry / 1000 }, details);

        bool ValidIceUrls(JsonElement urls) => urls.ValueKind == JsonValueKind.String ? ValidIceUrl(urls)
            : urls.ValueKind == JsonValueKind.Array && urls.GetArrayLength() > 0 && Array(urls).All(ValidIceUrl);
        bool ValidIceUrl(JsonElement value) => value.ValueKind == JsonValueKind.String && value.GetString() is { } url &&
            !url.Contains(key, StringComparison.Ordinal) && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "stun" or "stuns" or "turn" or "turns";
    }

    public override async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var (previous, text, replies) = ReadInput(request);
        var model = request.Model!;
        var options = Options(request);
        var end = options.Remove("end_chat", out var close) && close.ValueKind == JsonValueKind.True;
        if (previous is { Active: false } || replies.Length != 0 || text is null && !end && previous is not null)
            throw new ProviderRequestException("Retell AI requires a new turn in an ongoing chat.", 422);
        if (options.ContainsKey("chat_id")) throw new ProviderRequestException("Replay the protected Retell AI session instead of supplying chat_id.");
        var key = Key();
        using var client = Client();
        var auth = NativeHttp.Bearer(key);
        var stream = new AgentResponses(model, Id);
        yield return stream.Created();
        var chat = previous?.Session;
        var turnKey = options.Remove("idempotency_key", out var supplied) ? supplied.GetString() : null;
        if (chat is null)
        {
            options["agent_id"] = Element(model[5..]);
            var created = await NativeHttp.PostAsync<object, JsonElement>(client, "create-chat", options, auth, headers, Json, ct);
            chat = String(created, "chat_id");
            if (!Identifier(chat) || chat!.Contains(key, StringComparison.Ordinal) || String(created, "chat_status") is "ended" or "error")
                throw new JsonException("Retell AI did not create an ongoing chat.");
        }
        JsonElement messages = Element(System.Array.Empty<object>());
        if (text is not null || !end)
        {
            var turn = new { chat_id = chat, content = text ?? "", idempotency_key = turnKey ?? Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { chat, previous?.Item, text }))) };
            var response = await NativeHttp.PostAsync<object, JsonElement>(client, "create-chat-completion", turn, auth, headers, Json, ct);
            messages = Safe(Property(response, "messages"), key);
            if (messages.ValueKind != JsonValueKind.Array) throw new JsonException("Missing Retell AI messages.");
        }
        JsonElement? cost = null;
        if (end)
        {
            using var finish = new HttpRequestMessage(HttpMethod.Patch, $"end-chat/{chat}");
            auth(finish.Headers);
            using var closed = await NativeHttp.SendAsync(client, finish, ct);
            // This is a chat total, not a price to attribute to every completion.
            var final = await NativeHttp.GetAsync<JsonElement>(client, $"get-chat/{chat}", auth, ct);
            if (Property(final, "chat_cost") is { ValueKind: JsonValueKind.Object } bill) cost = Safe(bill, key);
        }
        var receipt = Receipt(chat!, null, !end, model: model);
        foreach (var part in stream.Tool(receipt.Item)) yield return part;
        var calls = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var message in Array(messages))
        {
            var role = String(message, "role");
            var content = String(message, "content");
            if (role is "agent" or "transfer_target" && content is not null)
                foreach (var part in stream.Text(content)) yield return part;
            if (String(message, "tool_call_id") is not { } id) continue;
            if (role == "tool_call_invocation") calls[id] = message;
            if (role != "tool_call_result" || !calls.Remove(id, out var invocation)) continue;
            var args = JsonSerializer.Deserialize<JsonElement>(String(invocation, "arguments") ?? "{}");
            var tool = AgentWireMetadata.Activity(Id, id, String(invocation, "name") ?? "tool", message, args, IsFalse(message, "successful"));
            foreach (var part in stream.Tool(tool)) yield return part;
        }
        var usage = cost is { } total ? new ResponseUsage { AdditionalProperties = total.Deserialize<Dictionary<string, JsonElement>>() } : null;
        yield return stream.Finished(new { chat_id = chat, messages, chat_cost = cost, ended = end }, usage);
    }
}
