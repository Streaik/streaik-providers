using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Streaik.OpenAI.Models;

namespace Streaik.Providers.Copilot;

/// <summary>Host-owned delegated Graph authentication and caller-bound conversation protection.</summary>
public interface ICopilotDelegation
{
    Task<string> GetGraphTokenAsync(CancellationToken ct);
    string ProtectConversation(string state);
    string UnprotectConversation(string reference);
}

public static class CopilotRegistration
{
    public static IServiceCollection AddCopilot(this IServiceCollection services)
    {
        services.AddHttpClient(CopilotProvider.Id, client => client.Timeout = TimeSpan.FromMinutes(4))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
        return services.AddProvider<CopilotProvider>(CopilotProvider.Id);
    }
}

public sealed partial class CopilotProvider(IHttpClientFactory clients, ICopilotDelegation delegation, ILogger<CopilotProvider> logger) :
    IHostAuthenticatedModelProvider, IChatCompletionsProvider, IResponsesProvider, IMessagesProvider
{
    public const string Id = "copilot";
    private const string ModelId = "copilot/copilot";
    private const string Conversations = "https://graph.microsoft.com/beta/copilot/conversations";
    private const string CreationTool = "create_conversation", CreationTitle = "Create Copilot conversation";
    private const string CreationCallPrefix = "copilot_create_";
    private const string ActivityKey = "streaik_copilot_activity";
    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        ct.ThrowIfCancellationRequested();
        yield return new() { Id = Id, OwnedBy = Id, Name = "Microsoft 365 Copilot", Type = "language",
            Description = "Microsoft 365 Copilot Chat with delegated Microsoft Graph grounding." };
    }

    private sealed record Options(string? Continuation = null, string TimeZone = "UTC");
    private sealed record Prompt(string Text, string[] Context, Options Options);
    private sealed record Conversation(string Id, int TurnCount = 0, string? LastAssistantId = null);
    private sealed record Source(string Url, string Title);
    private sealed record Answer(string Text, Source[] Sources, string Continuation);
    private sealed record ConversationActivity(string CallId, string Continuation);
    private sealed record Update(string? Delta = null, Answer? Completed = null, ConversationActivity? Created = null);

    private async IAsyncEnumerable<Update> SendTurnAsync(Prompt prompt, bool stream, [EnumeratorCancellation] CancellationToken ct)
    {
        var thread = prompt.Options.Continuation is { } reference ? RestoreConversation(reference) : null;
        var token = await delegation.GetGraphTokenAsync(ct);
        using var client = clients.CreateClient(Id);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(4));
        ct = deadline.Token;
        if (thread is null)
        {
            using var created = await PostAsync(client, Conversations, new { }, token, false, ct);
            var result = await ReadJsonAsync(created, ct);
            var id = String(result, "id");
            if (string.IsNullOrWhiteSpace(id) || id is "." or ".." || id.Length > 1024) throw InvalidGraphReply();
            thread = new(id);
            yield return new(Created: new(CreationCallPrefix + Guid.NewGuid().ToString("N"), Protect(thread)));
        }

        var body = new Dictionary<string, object> { ["message"] = new { text = prompt.Text },
            ["locationHint"] = new { timeZone = prompt.Options.TimeZone } };
        if (prompt.Context.Length != 0)
            body["additionalContext"] = prompt.Context.Select(text => new { text, description = "Caller instructions" });
        var path = $"{Conversations}/{Uri.EscapeDataString(thread.Id)}/{(stream ? "chatOverStream" : "chat")}";
        using var response = await PostAsync(client, path, body, token, stream, ct);

        if (!stream)
        {
            var result = await ReadJsonAsync(response, ct);
            if (ReadSnapshot(result, thread, prompt.Text) is not { IsFinal: true } final) throw InvalidGraphReply();
            yield return new(Completed: Complete(thread, final));
            yield break;
        }

        if (response.Content.Headers.ContentType?.MediaType != "text/event-stream") throw InvalidGraphReply();
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        var emitted = "";
        Snapshot? terminal = null;
        string? assistantId = null;
        var frames = 0;
        // A creation receipt tells us the thread, but not whether a previously interrupted
        // turn was committed upstream. Wait for the new committed pair instead of replaying a draft.
        var recovering = prompt.Options.Continuation is not null && thread.TurnCount == 0;
        await foreach (var frame in ReadGraphEventsAsync(input, ct))
        {
            frames++;
            if (frame.Type == "error") throw InvalidStream("upstream_error_event", frames);
            if (frame.Data.Trim() is "[DONE]") break;
            if (string.IsNullOrWhiteSpace(frame.Data)) continue;
            using var json = ParseJson(frame.Data, frames);
            if (json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("error", out _))
                throw InvalidStream("upstream_error_payload", frames);
            if (ReadSnapshot(json.RootElement, thread, prompt.Text, assistantId) is not { } snapshot) continue;
            if (snapshot.IsFinal) terminal = snapshot;
            else if (terminal is not null || recovering) continue;
            if (snapshot.Text.StartsWith(emitted, StringComparison.Ordinal) && snapshot.Text.Length > emitted.Length)
            {
                var previous = emitted.Length;
                emitted = snapshot.Text;
                assistantId ??= snapshot.AssistantId;
                yield return new(Delta: emitted[previous..]);
            }
        }

        // EOF can terminate a committed snapshot, but does not commit an intermediate answer on its own.
        if (terminal is null) throw InvalidStream("missing_committed_snapshot", frames);
        if (terminal.Text.TrimEnd() != emitted.TrimEnd()) throw InvalidStream("rewritten_answer", frames);
        yield return new(Completed: Complete(thread, terminal with { Text = emitted }));
    }

    private string Protect(Conversation thread) => delegation.ProtectConversation(JsonSerializer.Serialize(thread, Json));

    private Answer Complete(Conversation thread, Snapshot snapshot) => new(snapshot.Text, snapshot.Sources,
        Protect(new Conversation(thread.Id, snapshot.TurnCount, snapshot.AssistantId)));

    private Conversation RestoreConversation(string reference)
    {
        var state = delegation.UnprotectConversation(reference);
        try
        {
            if (JsonSerializer.Deserialize<Conversation>(state, Json) is { Id: { Length: > 0 and <= 1024 } id, TurnCount: >= 0 } thread
                && !string.IsNullOrWhiteSpace(id) && id is not ("." or "..")) return thread;
        }
        catch (JsonException) { }
        throw new ProviderRequestException("Invalid Microsoft 365 Copilot continuation reference.");
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, object payload, string token, bool stream, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(payload, options: Json) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.ParseAdd(stream ? "text/event-stream" : "application/json");
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.IsSuccessStatusCode) return response;
        var status = response.StatusCode;
        response.Dispose();
        // Never forward Graph's raw errors, which can include tenant data and request details.
        throw status switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new ProviderRequestException("Microsoft Graph denied Copilot access. Check delegated consent and the caller's Copilot license.", 403),
            HttpStatusCode.NotFound or HttpStatusCode.Gone => new ProviderRequestException("The Microsoft 365 Copilot conversation or service is unavailable.", (int)status),
            HttpStatusCode.TooManyRequests => new ProviderRequestException("Microsoft 365 Copilot is rate limited.", 429),
            _ => InvalidGraphReply()
        };
    }

    private sealed record Snapshot(string Text, string? AssistantId, int TurnCount, bool IsFinal, Source[] Sources);

    private static Snapshot? ReadSnapshot(JsonElement result, Conversation thread, string prompt, string? currentAssistantId = null)
    {
        if (result.ValueKind != JsonValueKind.Object || result.TryGetProperty("error", out _)
            || String(result, "id") is { } id && id != thread.Id) throw InvalidGraphReply();
        if (!result.TryGetProperty("messages", out var messages) || messages.ValueKind != JsonValueKind.Array) return null;
        var items = messages.EnumerateArray().ToArray();
        if (items.Length == 0) return null;
        var count = result.TryGetProperty("turnCount", out var turns) && turns.ValueKind == JsonValueKind.Number && turns.TryGetInt32(out var value) ? value : 0;
        var assistant = items[^1];
        var assistantId = String(assistant, "id");
        if (assistantId is not null && assistantId == thread.LastAssistantId || String(assistant, "role") is "user" or "system") return null;
        var text = String(assistant, "text");
        if (string.IsNullOrEmpty(text)) return null;
        var sameAssistant = currentAssistantId is not null && assistantId == currentAssistantId;
        var pair = items.Length >= 2 && (MatchesPrompt(String(items[^2], "text"), prompt)
            || String(items[^2], "role") == "user" && String(assistant, "role") == "assistant");
        var final = count > thread.TurnCount && (sameAssistant || pair);
        if (!final && (items.Length != 1 || count != 0 || MatchesPrompt(text, prompt)
            || currentAssistantId is not null && assistantId is not null && !sameAssistant)) return null;
        return new(text, assistantId, count, final, final ? Sources(assistant) : []);
    }

    private static bool MatchesPrompt(string? echo, string prompt) => echo is not null
        && echo.ReplaceLineEndings("\n").Trim().Equals(prompt.ReplaceLineEndings("\n").Trim(), StringComparison.Ordinal);

    private static Source[] Sources(JsonElement assistant)
    {
        if (!assistant.TryGetProperty("attributions", out var attributions) || attributions.ValueKind != JsonValueKind.Array) return [];
        var sources = new Dictionary<string, Source>(StringComparer.Ordinal);
        foreach (var attribution in attributions.EnumerateArray())
        {
            var url = String(attribution, "seeMoreWebUrl");
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
                || uri.UserInfo.Length != 0 || uri.Host.Length == 0) continue;
            var title = String(attribution, "providerDisplayName");
            if (!sources.ContainsKey(uri.AbsoluteUri) || !string.IsNullOrWhiteSpace(title))
                sources[uri.AbsoluteUri] = new(uri.AbsoluteUri, string.IsNullOrWhiteSpace(title) ? uri.AbsoluteUri : title);
        }
        return sources.Values.ToArray();
    }

    private static string? String(JsonElement node, string key) => node.ValueKind == JsonValueKind.Object
        && node.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            return doc.RootElement.Clone();
        }
        catch (JsonException) { throw InvalidGraphReply(); }
    }

    private async IAsyncEnumerable<(string Type, string Data)> ReadGraphEventsAsync(Stream input, [EnumeratorCancellation] CancellationToken ct)
    {
        using var reader = new StreamReader(input, leaveOpen: true);
        var data = new StringBuilder();
        var type = "";
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.Length == 0)
            {
                if (data.Length > 0 || type == "error") yield return (type, data.ToString());
                type = "";
                data.Clear();
                continue;
            }
            if (line.StartsWith("event:", StringComparison.Ordinal)) type = line[6..].TrimStart(' ');
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            if ((long)data.Length + line.Length > 16 * 1024 * 1024) throw InvalidStream("oversized_event", null);
            if (data.Length > 0) data.Append('\n');
            data.Append(line.AsSpan(line.Length > 5 && line[5] == ' ' ? 6 : 5));
        }
        // Microsoft Graph may close after the last event without a blank separator. Only a complete
        // JSON snapshot can be committed; a truncated JSON frame still fails validation.
        if (data.Length > 0 || type == "error") yield return (type, data.ToString());
    }

    private JsonDocument ParseJson(string data, int frames)
    {
        try { return JsonDocument.Parse(data); }
        catch (JsonException) { throw InvalidStream("malformed_event", frames); }
    }

    private ProviderRequestException InvalidStream(string reason, int? frames)
    {
        logger.LogWarning("Microsoft 365 Copilot stream failed: {Reason}; Graph events read: {EventCount}.", reason, frames);
        return InvalidGraphReply();
    }

    private static ProviderRequestException InvalidGraphReply() => new("Microsoft Graph did not return a valid Copilot turn.", 502);
}
