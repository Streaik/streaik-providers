using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed record SessionAgentReference(string Item, string Model, string Session, string? Cursor, bool Active,
    Dictionary<string, string>? Approvals = null, string? Run = null, string[]? TemporaryFiles = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? State = null);

internal interface ISessionAgentReceipts
{
    void EnsureAvailable(string provider);
    string CallerScope(string provider);
    string Write(string provider, SessionAgentReference reference);
    SessionAgentReference Read(string provider, string token);
}

internal abstract class SessionAgentWire(string provider, string name, string sessionTool, string receiptPrefix,
    IHttpClientFactory clients, IProviderCredentials credentials, ISessionAgentReceipts? protection)
    : IResponsesProvider, IModelListingProvider, INativeChatOptionsProvider
{
    protected const string AgentModel = "agent";
    private static readonly HashSet<string> NoReservedOptions = new(StringComparer.Ordinal);

    protected static IServiceCollection Register<T>(IServiceCollection services, string provider, string address) where T : class
    {
        ProviderServiceCollectionExtensions.AddClient(services, provider, address);
        return services.AddProvider<T>(provider);
    }

    public virtual async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        ct.ThrowIfCancellationRequested();
        if (!string.IsNullOrWhiteSpace(credentials.GetApiKey(provider)))
            yield return new() { Id = AgentModel, Name = name, OwnedBy = name, Type = "language", Tags = ["agent"] };
    }

    public virtual async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await foreach (var part in StreamResponseAsync(request, headers, ct))
        {
            if (part is ResponseCompleted completed) return completed.Response;
            if (part is ResponseIncompleteEvent incomplete) return incomplete.Response;
            if (part is ResponseFailed failed) return failed.Response;
        }
        throw new JsonException($"{name} did not return a terminal response.");
    }

    public abstract IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct);

    protected HttpClient Client() => clients.CreateClient(provider);
    protected HttpClient Client(string name) => clients.CreateClient(name);
    protected string? ConfiguredKey() => credentials.GetApiKey(provider);
    protected string Key() => RequiredKey(credentials, provider);
    protected virtual bool IsSessionModel(string model) => model == AgentModel;
    protected virtual bool CanResumeModel(SessionAgentReference reference, string model) => reference.Model == model;
    protected virtual bool IsValidReference(SessionAgentReference reference) => Identifier(reference.Session);
    protected virtual bool SupportsClientTools => false;
    protected virtual bool RevealSessionId => true;
    protected Dictionary<string, JsonElement> Options(ResponseRequest request) => AgentWireMetadata.ScopedOptions(request, provider, NoReservedOptions);

    protected (SessionAgentReference? Previous, string? Text, ResponseMcpApprovalResponseItem[] Replies) ReadInput(ResponseRequest request)
    {
        var (previous, user, replies) = ReadTurn(request);
        var text = user is not null
            ? user.Content.Text ?? string.Join('\n', (user.Content.Parts ?? []).Select(part => part is InputTextPart t ? t.Text
                : throw new ProviderRequestException($"Use native {name} options to configure the agent workspace; this turn accepts only text.", 422)))
            : request.Input?.Text;
        return (previous, string.IsNullOrWhiteSpace(text) ? null : text, replies);
    }

    protected (SessionAgentReference? Previous, ResponseInputMessage? User, ResponseMcpApprovalResponseItem[] Replies) ReadTurn(ResponseRequest request)
    {
        if (request.Model is not { } model || !IsSessionModel(model)) throw new ProviderRequestException($"Select a {name} model from discovery.", 422);
        var choice = request.ToolChoice is JsonElement { ValueKind: JsonValueKind.String } value ? value.GetString() : request.ToolChoice as string;
        if (!SupportsClientTools && (request.Tools?.Any() == true || request.ToolChoice is not null && choice is not ("none" or "auto")))
            throw new ProviderRequestException($"{name} executes its configured tools, not client tools.", 422);
        Receipts().EnsureAvailable(provider);
        var items = request.Input?.Items ?? [];
        var position = -1;
        SessionAgentReference? previous = null;
        for (var i = items.Count - 1; i >= 0; i--)
        {
            if (items[i] is not ResponseMcpCallItem { Id: { } id, ServerLabel: var server } item
                || server != provider || !id.StartsWith(receiptPrefix, StringComparison.Ordinal)) continue;
            if (item.Name != sessionTool || item.Status != "completed" || item.Output is not { } output
                || String(output, "receipt") is not { } token) throw InvalidReceipt();
            previous = ReadReference(token, model);
            if (previous.Item != id || RevealSessionId && String(output, "session_id") != previous.Session) throw InvalidReceipt();
            position = i;
            break;
        }

        var user = items.Skip(position + 1).OfType<ResponseInputMessage>().LastOrDefault(item => item.Role == ResponseRole.User);
        var replies = items.Reverse().TakeWhile(item => item is not ResponseInputMessage { Role: ResponseRole.User })
            .OfType<ResponseMcpApprovalResponseItem>().Reverse().ToArray();
        return (previous, user, replies);
    }

    protected SessionAgentReference ReadReference(string token, string model)
    {
        var reference = Receipts().Read(provider, token);
        if (!CanResumeModel(reference, model) || !IsValidReference(reference)) throw InvalidReceipt();
        return reference;
    }

    protected (ResponseMcpCallItem Item, string Token) Receipt(string session, string? cursor, bool active,
        Dictionary<string, string>? approvals = null, string? run = null, string model = AgentModel, string[]? temporaryFiles = null,
        JsonElement? state = null)
    {
        var id = receiptPrefix + Guid.NewGuid().ToString("N");
        var token = Receipts().Write(provider, new(id, model, session, cursor, active, approvals, run, temporaryFiles, state));
        return (AgentWireMetadata.Activity(provider, id, sessionTool, RevealSessionId
            ? Element(new { session_id = session, receipt = token }) : Element(new { receipt = token })), token);
    }

    private ISessionAgentReceipts Receipts() => protection ?? throw new ProviderRequestException($"Protected {name} session receipts are not configured.", 501);
    protected string ReceiptCallerScope() => Receipts().CallerScope(provider);
    private ProviderRequestException InvalidReceipt() => new($"Invalid or unavailable {name} session receipt.", 403);

    protected static JsonElement Element<T>(T value) => JsonSerializer.SerializeToElement(value, Json);
    protected static bool Identifier(string? id) => id is { Length: > 0 and <= 200 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
    protected static long? Number(JsonElement root, string field) => Property(root, field) is { ValueKind: JsonValueKind.Number } value
        && value.TryGetInt64(out var number) && number >= 0 ? number : null;
    protected static int? SumTokens(params int?[] counts) => counts.All(count => count is null) ? null
        : (int)Math.Min(int.MaxValue, counts.Sum(count => (long)(count ?? 0)));
    protected static IEnumerable<JsonElement> Array(JsonElement value) => value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : [];
    protected static bool IsFalse(JsonElement root, string field) => Property(root, field).ValueKind == JsonValueKind.False;
    protected static string Redact(string value, string key) => value.Replace(key, "[redacted]", StringComparison.Ordinal);

    protected static JsonElement Safe(JsonElement value, string key) => StripCredential(AgentWireMetadata.Safe(value), key);
    private static JsonElement StripCredential(JsonElement value, string key) => value.ValueKind switch
    {
        JsonValueKind.Object => Element(value.EnumerateObject().Where(field => !field.Name.Contains(key, StringComparison.Ordinal))
            .ToDictionary(field => field.Name, field => StripCredential(field.Value, key), StringComparer.Ordinal)),
        JsonValueKind.Array => Element(value.EnumerateArray().Select(item => StripCredential(item, key))),
        JsonValueKind.String => Element(Redact(value.GetString()!, key)),
        _ => value
    };

    protected static HttpRequestMessage SseGet(string path, string key)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        NativeHttp.Bearer(key)(request.Headers);
        request.Headers.Accept.ParseAdd("text/event-stream");
        return request;
    }

    protected static async Task<bool> ReadNextAsync<T>(IAsyncEnumerator<T> stream, CancellationToken ct)
    {
        try { return await stream.MoveNextAsync(); }
        catch (IOException) when (!ct.IsCancellationRequested) { return false; }
    }
}
