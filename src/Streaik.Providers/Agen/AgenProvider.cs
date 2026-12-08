using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class AgenProviderRegistration
{
    public static IServiceCollection AddAgen(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, AgenProvider.Id, "https://api.agenhq.com/");
        return services.AddProvider<AgenProvider>(AgenProvider.Id);
    }
}

internal sealed class AgenProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, AgenProvider.Id, "v1/"), IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "agen";
    internal const string ReceiptPrefix = "agen-session-";
    internal const string SessionTool = "create_agen_session";
    private const string Sessions = "api/v1/sessions";
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(750);
    private static readonly TimeSpan PollTimeout = TimeSpan.FromMinutes(3);

    protected override Action<HttpRequestHeaders> ChatAuth()
    {
        var key = ApiKey();
        return headers => headers.Add("x-api-key", key);
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in StaticModelListing.ListAsync(Id, ConfiguredApiKey(), ct))
        {
            model.Tags = ["agent"];
            yield return model;
        }
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await foreach (var part in StreamResponseAsync(request, headers, ct))
        {
            if (part is ResponseCompleted completed) return completed.Response!;
            if (part is ResponseFailed failed) return failed.Response!;
            if (part is ResponseIncompleteEvent incomplete) return incomplete.Response!;
        }
        throw new IOException("Agen did not finish the turn.");
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var message = AgentResponses.LatestText(request) ?? request.Instructions;
        if (string.IsNullOrWhiteSpace(message)) throw new ProviderRequestException("Agen requires a user message.");
        var model = request.Model ?? "agent";
        // Agen's scoped model option selects the session model, never the gateway route.
        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "stream", "agent" });
        var sessionId = Option("session_id", "sessionId")
            ?? AgentWireMetadata.Continuation(request, Id, SessionTool, ReceiptPrefix, "session_id");
        var wire = new AgentResponses(model, Id);
        using var client = CreateClient();
        var auth = ChatAuth();
        JsonElement? created = null;
        if (sessionId is null)
        {
            var body = options.Where(entry => entry.Key is not ("sessionId" or "session_id" or "branchName" or "branch"
                or "autoCommit" or "session_model" or "client_id" or "message" or "stream")).ToDictionary();
            body["branch_name"] = JsonSerializer.SerializeToElement(Option("branch_name", "branchName", "branch") ?? $"streaik/agen-{Guid.NewGuid():N}");
            body["auto_commit"] = options.TryGetValue("auto_commit", out var auto) || options.TryGetValue("autoCommit", out auto)
                ? auto : JsonSerializer.SerializeToElement(false);
            if ((Option("session_model", "model") ?? (model == "agent" ? null : model)) is { } sessionModel)
                NativeMediaOptions.Set(body, "model", sessionModel);
            created = await NativeHttp.PostAsync<Dictionary<string, JsonElement>, JsonElement>(client, Sessions, body, auth, headers, Json, ct);
            sessionId = String(created.Value, "id") ?? throw new IOException("Agen did not return a session ID.");
        }
        if (sessionId is "." or ".." || sessionId.Length is 0 or > 256 || sessionId.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.')))
            throw new ProviderRequestException("Invalid Agen session ID.");
        var path = $"{Sessions}/{sessionId}";
        var sent = await NativeHttp.PostAsync<object, JsonElement>(client, path + "/messages",
            new { message, client_id = Option("client_id") ?? $"streaik-{Guid.NewGuid():N}" }, auth, headers, Json, ct);
        var marker = String(sent, "id") ?? throw new IOException("Agen did not return a message event ID.");

        yield return wire.Created();
        if (created is { } receipt)
        {
            var output = JsonSerializer.SerializeToElement(new { session_id = sessionId, session = AgentWireMetadata.Safe(receipt) }, Json);
            foreach (var part in wire.Tool(AgentWireMetadata.Activity(Id, ReceiptPrefix + sessionId, SessionTool, output))) yield return part;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var events = new List<JsonElement>();
        var sources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<object>();
        var conversationPath = path + "/events";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(PollTimeout);
        while (true)
        {
            var response = await NativeHttp.GetAsync<JsonElement>(client, conversationPath, auth, timeout.Token, Json);
            if (response.ValueKind != JsonValueKind.Array) throw new JsonException("Expected Agen session events.");
            var turn = Array(response).SkipWhile(item => String(item, "id") != marker).Skip(1)
                .TakeWhile(item => String(item, "type") != "user_message").ToArray();
            foreach (var item in turn)
            {
                var id = String(item, "id") ?? item.GetRawText();
                if (!seen.Add(id)) continue;
                var raw = AgentWireMetadata.Safe(item);
                events.Add(raw);
                var type = String(item, "type") ?? "agen_event";
                var payload = Property(raw, "payload");
                foreach (var url in Links(payload)) sources.Add(url);
                files.AddRange(EventFiles(type, payload, raw));
                if (type is ("agent_message" or "system_message") && String(payload, "message") is { Length: > 0 } text)
                {
                    foreach (var part in wire.Text(text)) yield return part;
                }
                else
                {
                    var input = Property(payload, "input");
                    foreach (var part in wire.Tool(AgentWireMetadata.Activity(Id, $"agen-event-{events.Count}",
                        String(payload, "tool_name") ?? type, raw, input.ValueKind == JsonValueKind.Undefined ? null : input,
                        failed: Failed(item)))) yield return part;
                }
            }

            JsonElement session = default;
            try { session = await NativeHttp.GetAsync<JsonElement>(client, path, auth, timeout.Token, Json); }
            catch (HttpRequestException) when (turn.Any(Terminal)) { }
            var state = String(session, "agent_status") ?? String(session, "status");
            if (turn.Any(Terminal) || turn.Length > 0 && !turn.Any(item => String(item, "status") is "queued" or "processing")
                && state is not null && !Busy(state))
            {
                var metadata = new { session_id = sessionId, status = String(session, "status"), agent_status = String(session, "agent_status"),
                    session = AgentWireMetadata.Safe(session), events, sources, files };
                var usage = Property(session, "usage") is { ValueKind: JsonValueKind.Object } rawUsage
                    ? rawUsage.Deserialize<ResponseUsage>(ResponseJson.Default) : null;
                if (state is "cancelled" or "canceled") yield return wire.Incomplete(wire.Result("incomplete", metadata, usage));
                else if (state is "failed" or "error" or "errored" || turn.Any(item => String(item, "type") is "session_closed" or "merge_request_closed"))
                    yield return wire.Failed(metadata, "Agen did not complete this turn.", usage);
                else yield return wire.Finished(metadata, usage);
                yield break;
            }
            await Task.Delay(PollInterval, timeout.Token);
        }

        string? Option(params string[] names) => names.Select(name => options.GetValueOrDefault(name))
            .FirstOrDefault(value => value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())) is { ValueKind: JsonValueKind.String } value
            ? value.GetString() : null;
    }

    private static bool Terminal(JsonElement item) => String(item, "type") is "session_finished" or "session_closed" or "merge_request_merged" or "merge_request_closed";
    private static bool Failed(JsonElement item) => String(item, "type") is "session_closed" or "merge_request_closed"
        or "agent_alert_created" || String(item, "status") is "failed" or "error" or "canceled" or "cancelled"
        || Property(Property(item, "payload"), "is_error").ValueKind == JsonValueKind.True;
    private static bool Busy(string state) => state.Trim().ToLowerInvariant() is "queued" or "processing" or "running" or "busy" or "working" or "in_progress" or "active";

    private static IEnumerable<object> EventFiles(string type, JsonElement payload, JsonElement raw)
    {
        var path = String(payload, "file_path") ?? String(payload, "path") ?? String(payload, "destination_path") ?? type;
        if (!path.EndsWith(".diff", StringComparison.OrdinalIgnoreCase)) path += ".diff";
        var executable = String(payload, "executable") ?? "command";
        foreach (var (field, filename) in new[] { ("diff", path), ("output", executable + "-output.txt"), ("stdout", "stdout.txt"), ("stderr", "stderr.txt") })
        {
            if (String(payload, field) is not { Length: > 0 } text) continue;
            var file = EmbeddedAttachment.Create(Encoding.UTF8.GetBytes(text), "text/plain", filename);
            yield return new { name = file.Filename, url = $"data:text/plain;base64,{Convert.ToBase64String(file.Bytes)}", media_type = "text/plain", raw };
        }
    }

    private static IEnumerable<string> Links(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
            foreach (var field in value.EnumerateObject()) foreach (var url in Links(field.Value)) yield return url;
        if (value.ValueKind == JsonValueKind.Array)
            foreach (var entry in value.EnumerateArray()) foreach (var url in Links(entry)) yield return url;
        if (value.ValueKind == JsonValueKind.String && Uri.TryCreate(value.GetString(), UriKind.Absolute, out var uri)
            && (uri.Scheme is "https" or "http") && string.IsNullOrEmpty(uri.UserInfo)) yield return uri.AbsoluteUri;
    }
}
