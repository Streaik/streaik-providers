using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class EverrunsRegistration
{
    public static IServiceCollection AddEverruns(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, EverrunsProvider.Id, "https://app.everruns.com/api/v1/");
        return services.AddProvider<EverrunsProvider>(EverrunsProvider.Id);
    }
}

internal sealed record EverrunsSession(string Item, string Agent, string Channel, string Session, string? Turn,
    string? Message, long Sequence, string? Event, bool Pending);

internal interface IEverrunsSessionReceipts
{
    void EnsureAvailable();
    string Write(EverrunsSession session);
    EverrunsSession Read(string token);
}

internal sealed partial class EverrunsProvider(IHttpClientFactory clients, IProviderCredentials credentials, IEverrunsSessionReceipts? protection = null)
    : IResponsesProvider, IModelListingProvider, INativeChatOptionsProvider
{
    internal const string Id = "everruns", SessionTool = "everruns_session", ReceiptPrefix = "everruns-session-";
    internal const string ApprovalPrefix = "everruns-approval-", QuestionPrefix = "everruns-question-";
    internal const string ApprovalNotice = "Everruns is waiting for tool approval. Continue this session using /v1/responses or /api/chat.";

    private sealed record Channel(string Id, bool Explicit, bool Text, bool Images, bool Files);

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        const int limit = 100;
        for (var offset = 0; ;)
        {
            var page = await GetAsync(client, key, $"platform/agents?offset={offset}&limit={limit}", ct);
            var rows = Property(page, "data");
            if (rows.ValueKind != JsonValueKind.Array) throw new JsonException("Everruns returned an invalid agent list.");
            foreach (var agent in rows.EnumerateArray())
            {
                if (String(agent, "id") is not { } id || !Identifier(id) || !seen.Add(id)) continue;
                if (!Array(Property(agent, "channels")).Any(Live)) continue;
                if (await ResolveChannelAsync(client, key, agent, null, ct) is null) continue;
                yield return new() { Id = id, Name = Redact(String(agent, "name") ?? id, key), OwnedBy = "Everruns", Type = "language", Tags = ["agent"] };
            }
            if (rows.GetArrayLength() == 0) yield break;
            offset += rows.GetArrayLength();
            if (Number(page, "total") is { } total ? offset >= total : rows.GetArrayLength() < limit) yield break;
        }
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await foreach (var part in StreamResponseAsync(request, headers, ct))
        {
            if (part is ResponseCompleted completed) return completed.Response;
            if (part is ResponseIncompleteEvent incomplete) return incomplete.Response;
            if (part is ResponseFailed failed) return failed.Response;
        }
        throw new JsonException("Everruns returned no terminal response.");
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var key = RequiredKey(credentials, Id);
        var model = request.Model;
        if (model is null || !Identifier(model)) throw new ProviderRequestException("Select an Everruns agent from model discovery.", 422);
        var choice = request.ToolChoice is JsonElement { ValueKind: JsonValueKind.String } value ? value.GetString() : request.ToolChoice as string;
        if (request.Tools?.Any() == true || request.ToolChoice is not null && choice is not ("none" or "auto"))
            throw new ProviderRequestException("Everruns uses the selected agent's configured tools.", 422);
        var options = AgentWireMetadata.ScopedOptions(request, Id, new HashSet<string>(StringComparer.Ordinal));
        if (options.Keys.Any(name => name != "title") || options.TryGetValue("title", out var titleOption) && titleOption.ValueKind != JsonValueKind.String)
            throw new ProviderRequestException("Everruns accepts only the native session title option.", 422);

        var receipts = protection ?? throw new ProviderRequestException("This gateway has not configured protected Everruns session receipts.", 501);
        receipts.EnsureAvailable();
        var input = request.Input?.Items ?? [];
        var receiptPosition = -1;
        EverrunsSession? previous = null;
        for (var i = input.Count - 1; i >= 0; i--)
        {
            if (input[i] is not ResponseMcpCallItem { Id: { } id, ServerLabel: Id, Name: SessionTool } receipt || !id.StartsWith(ReceiptPrefix, StringComparison.Ordinal)) continue;
            if (receipt.Status != "completed" || receipt.Output is not { } output || String(output, "receipt") is not { } token)
                throw InvalidReceipt();
            previous = receipts.Read(token);
            if (previous.Item != id || previous.Agent != model || String(output, "session_id") != previous.Session) throw InvalidReceipt();
            receiptPosition = i;
            break;
        }

        var frontier = input.Skip(receiptPosition + 1).ToArray();
        // A form or approval can appear before the receipt in the same assistant message. Its reply must be after the last user turn.
        var afterUser = input.Reverse().TakeWhile(item => item is not ResponseInputMessage { Role: ResponseRole.User }).Reverse().ToArray();
        var approvalReplies = afterUser.OfType<ResponseMcpApprovalResponseItem>().ToArray();
        var questionReplies = afterUser.OfType<ResponseFunctionCallOutputItem>().Where(item => item.CallId?.StartsWith(QuestionPrefix, StringComparison.Ordinal) == true).ToArray();
        if ((approvalReplies.Length > 0 || questionReplies.Length > 0) && (previous?.Pending != true || approvalReplies.Length > 0 && questionReplies.Length > 0))
            throw StaleAction();
        var user = frontier.OfType<ResponseInputMessage>().LastOrDefault(item => item.Role == ResponseRole.User);
        var hasMessage = user is not null || !string.IsNullOrWhiteSpace(request.Input?.Text);
        if (hasMessage && (approvalReplies.Length > 0 || questionReplies.Length > 0)) throw StaleAction();
        if (!hasMessage && previous?.Pending != true) throw new ProviderRequestException("Everruns requires a new user message or a pending session receipt.", 422);

        using var client = clients.CreateClient(Id);
        var agent = await GetAsync(client, key, "platform/agents/" + Escape(model), ct);
        if (String(agent, "id") != model) throw new JsonException("Everruns returned a different agent.");
        var channel = await ResolveChannelAsync(client, key, agent, previous?.Channel, ct)
            ?? throw new ProviderRequestException("No eligible published Everruns API channel is available to this Personal Access Token for the selected agent.", 422);
        var path = SessionPath(channel.Id, previous?.Session);
        var body = hasMessage ? MessageBody(request.Input?.Text, user, channel) : null;
        var session = previous?.Session;
        if (session is null)
        {
            var title = options.TryGetValue("title", out var configuredTitle) ? configuredTitle.GetString() : null;
            session = UpstreamId(await PostAsync(client, key, path, new { title }, ct), "id");
            path = SessionPath(channel.Id, session);
        }

        var run = new Run(session);
        JsonElement snapshot = default;
        var wire = new AgentResponses(model, Id);
        if (previous is not null)
        {
            snapshot = await GetAsync(client, key, path, ct);
            if (String(snapshot, "id") != session) throw new JsonException("Everruns returned a different session.");
            run.Sequence = previous.Sequence;
            run.Event = previous.Event;
            if (Paused(snapshot))
            {
                if (!previous.Pending || previous.Turn is null || hasMessage) throw StaleAction();
                run.Turn = previous.Turn;
                run.Message = previous.Message;
                await VerifyPauseAsync(client, key, path, run, ct);
                if (approvalReplies.Length == 0 && questionReplies.Length == 0)
                {
                    yield return wire.Created();
                    foreach (var part in Pause(wire, run, snapshot, key, MakeReceipt(true))) yield return part;
                    yield break;
                }
                await SubmitAsync(client, key, path, run, snapshot, afterUser, approvalReplies, questionReplies, ct);
            }
            else if (!hasMessage || approvalReplies.Length != 0 || questionReplies.Length != 0) throw StaleAction();
        }

        if (hasMessage)
        {
            var admitted = await PostAsync(client, key, path + "/messages", body!, ct);
            if (String(admitted, "session_id") is { } admittedSession && admittedSession != session)
                throw new JsonException("Everruns admitted the message in a different session.");
            run.Message = UpstreamId(admitted, "id");
            run.Turn = String(admitted, "turn_id");
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        var completed = false;
        try
        {
            yield return wire.Created();
            foreach (var part in wire.Tool(MakeReceipt(false))) yield return part;
            await foreach (var output in ReadTurnAsync(client, key, path, run, deadline.Token))
            {
                if (output.Snapshot.ValueKind == JsonValueKind.Object)
                {
                    completed = true; // Pausing is not cancellation; leave the upstream turn parked.
                    foreach (var part in run.CloseText(wire, key)) yield return part;
                    foreach (var part in Pause(wire, run, output.Snapshot, key, MakeReceipt(true))) yield return part;
                    yield break;
                }
                if (output.Type is "turn.completed" or "turn.failed" or "turn.cancelled" or "turn.sealed")
                {
                    completed = true;
                    foreach (var part in run.CloseText(wire, key)) yield return part;
                    foreach (var part in wire.Tool(MakeReceipt(false))) yield return part;
                    var state = run.Metadata(output.Type);
                    var usage = run.Usage;
                    if (output.Type == "turn.failed") yield return wire.Failed(state, "Everruns reported a turn failure.", usage);
                    else if (output.Type is "turn.cancelled" or "turn.sealed") yield return wire.Incomplete(wire.Result("incomplete", state, usage));
                    else yield return wire.Finished(state, usage);
                    yield break;
                }
                foreach (var part in run.Project(output, wire, channel, key)) yield return part;
            }
            foreach (var part in run.CloseText(wire, key)) yield return part;
            foreach (var part in wire.Tool(MakeReceipt(false))) yield return part;
            yield return wire.Failed(run.Metadata("disconnected"), "The Everruns event stream ended before the turn completed.");
        }
        finally
        {
            if (!completed && deadline.IsCancellationRequested)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await PostAsync(client, key, path + "/cancel", new { }, cleanup.Token, read: false); }
                catch (Exception ex) when (ex is HttpRequestException or ProviderRequestException or IOException or OperationCanceledException) { }
            }
        }

        ResponseMcpCallItem MakeReceipt(bool pending)
        {
            var id = ReceiptPrefix + Guid.NewGuid().ToString("N");
            var token = receipts.Write(new(id, model, channel.Id, session, run.Turn, run.Message, run.Sequence, run.Event, pending));
            return AgentWireMetadata.Activity(Id, id, SessionTool, Element(new { session_id = session, receipt = token }));
        }
    }

    private static async Task<Channel?> ResolveChannelAsync(HttpClient client, string key, JsonElement agent, string? bound, CancellationToken ct)
    {
        var id = UpstreamId(agent, "id");
        var channels = await GetAsync(client, key, "platform/agents/" + Escape(id) + "/channels", ct);
        if (channels.ValueKind != JsonValueKind.Array) throw new JsonException("Everruns returned an invalid channel list.");
        foreach (var candidate in channels.EnumerateArray().Where(Live).Where(row => String(row, "agent_id") is null || String(row, "agent_id") == id)
            .Select(row => String(row, "id")).Where(Identifier).Order(StringComparer.Ordinal))
        {
            if (bound is not null && bound != candidate) continue;
            var cardPath = "channels/" + Escape(candidate!);
            using var request = Request(HttpMethod.Get, cardPath, key);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound) continue;
            await NativeHttp.EnsureSuccessAsync(response, request, client.DefaultRequestHeaders, ct);
            var card = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
            if (!Flag(card, "streaming") || !Array(Property(card, "auth")).Any(auth => String(auth, "type") == "personal_access_token")) continue;
            var input = Property(card, "input");
            // Treat an unrecognized mode as private; do not expose the model's working notes.
            return new(candidate!, String(agent, "communication") is not (null or "direct"), Flag(input, "text"), Flag(input, "images"), Flag(input, "files"));
        }
        return null;
    }

    private static bool Live(JsonElement row) => String(row, "channel_type") == "api" && String(row, "status") == "live" && Flag(row, "enabled");
    private static string SessionPath(string channel, string? session) => "channels/" + Escape(channel) + "/sessions" + (session is null ? "" : "/" + Escape(session));
    private static string Escape(string value) => Uri.EscapeDataString(value);
    private static bool Flag(JsonElement root, string key) => Property(root, key).ValueKind == JsonValueKind.True;
    private static long? Number(JsonElement root, string key) => Property(root, key) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var n) && n >= 0 ? n : null;
    private static bool Identifier(string? id) => id is { Length: > 0 and <= 200 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
    private static string UpstreamId(JsonElement root, string key) => String(root, key) is { } id && Identifier(id) ? id : throw new JsonException($"Everruns returned an invalid {key}.");
    private static JsonElement Element<T>(T value) => JsonSerializer.SerializeToElement(value, Json);
    private static string Redact(string value, string key) => value.Replace(key, "[redacted]", StringComparison.Ordinal);
    private static ProviderRequestException InvalidReceipt() => new("Invalid or unavailable Everruns session receipt.", 403);
    private static ProviderRequestException StaleAction() => new("The Everruns action is stale, incomplete, or does not match the pending session turn.", 409);

    private static HttpRequestMessage Request(HttpMethod method, string path, string key)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new("Bearer", key);
        return request;
    }

    private static Task<JsonElement> GetAsync(HttpClient client, string key, string path, CancellationToken ct)
        => NativeHttp.GetAsync<JsonElement>(client, path, NativeHttp.Bearer(key), ct, Json);

    private static async Task<JsonElement> PostAsync(HttpClient client, string key, string path, object body, CancellationToken ct, bool read = true)
    {
        using var request = Request(HttpMethod.Post, path, key);
        request.Content = JsonContent.Create(body, options: Json);
        using var response = await NativeHttp.SendAsync(client, request, ct);
        return read ? await NativeHttp.ReadAsync<JsonElement>(response, Json, ct) : default;
    }

    private static object MessageBody(string? text, ResponseInputMessage? user, Channel channel)
    {
        var content = new List<object>();
        var files = new List<object>();
        if (user?.Content.Text is { } plain) text = plain;
        if (!string.IsNullOrWhiteSpace(text)) AddText(text);
        foreach (var part in user?.Content.Parts ?? [])
        {
            switch (part)
            {
                case InputTextPart t: AddText(t.Text); break;
                case InputImagePart { FileId: null, ImageUrl: { } source } when channel.Images:
                    var image = Attachment(source);
                    if (image.Data is not null && image.MediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) != true) throw UnsupportedAttachment();
                    content.Add(new { type = "image", url = image.Url, base64 = image.Data, media_type = image.MediaType });
                    break;
                case InputFilePart { FileId: null } f when channel.Files && (f.FileData ?? f.FileUrl) is { } source:
                    var file = Attachment(source, raw: f.FileData is not null);
                    files.Add(new { name = f.Filename, url = file.Url, data = file.Data, media_type = file.MediaType });
                    break;
                default: throw UnsupportedAttachment();
            }
        }
        if (content.Count == 0 && files.Count == 0) throw new ProviderRequestException("Everruns requires a new user message.", 422);
        return new { message = new { role = "user", content }, files = files.Count > 0 ? files : null };

        void AddText(string value)
        {
            if (!channel.Text) throw new ProviderRequestException("The selected Everruns agent does not accept text.", 422);
            if (!string.IsNullOrWhiteSpace(value)) content.Add(new { type = "text", text = value });
        }
    }

    private static (string? Url, string? Data, string? MediaType) Attachment(string source, bool raw = false)
    {
        if (!raw && Uri.TryCreate(source, UriKind.Absolute, out var uri) && uri.Scheme == "https" && uri.UserInfo.Length == 0)
            return (source, null, null);
        if (source.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && source.IndexOf(';') is > 5 and var end
            && source.AsSpan(end).StartsWith(";base64,", StringComparison.OrdinalIgnoreCase) && source.Length > end + 8)
            return (null, source[(end + 8)..], source[5..end]);
        if (raw && !source.Contains(':') && source.Length > 0) return (null, source, null);
        throw UnsupportedAttachment();
    }

    private static ProviderRequestException UnsupportedAttachment() => new("Use an attachment type the Everruns agent accepts, with inline base64 or a public HTTPS URL.", 422);
}
