using System.Globalization;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class BrowserUseProviderRegistration
{
    public static IServiceCollection AddBrowserUse(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, BrowserUseProvider.Id, "https://api.browser-use.com/api/v4/");
        services.AddHttpClient(BrowserUseProvider.UploadClient)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false });
        return services.AddProvider<BrowserUseProvider>(BrowserUseProvider.Id);
    }
}

internal sealed record BrowserUseSession(string ItemId, Guid SessionId, Guid? WorkspaceId);

internal interface IBrowserUseSessionReceipts
{
    string? Write(BrowserUseSession session);
    BrowserUseSession Read(string token);
}

internal sealed partial class BrowserUseProvider(IHttpClientFactory clients, IProviderCredentials credentials,
    IBrowserUseSessionReceipts? receipts = null) : IResponsesProvider, IModelListingProvider, INativeChatOptionsProvider
{
    internal const string Id = "browseruse";
    internal const string UploadClient = "browseruse-uploads";
    internal const string SessionTool = "browseruse_session";
    internal const string ReceiptPrefix = "browseruse-session-";
    private const string DefaultModel = "agent";
    private const string KeyHeader = "X-Browser-Use-API-Key";
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
    private static readonly string[] Models = [DefaultModel, "bu-ultrafast", "bu-fast", "bu-4.0-mini", "bu-4.0", "bu-4.0-pro",
        "mimo-v2.6-pro", "mimo-v2.6-flash", "deepseek-v4.1-flash", "glm-5.2", "grok-4.5", "grok-4.6", "glm-5.3-flash",
        "kimi-k3", "minimax-m3", "claude-opus-4.7", "claude-opus-4.8", "claude-opus-5", "claude-opus-5-5", "claude-fable-5",
        "claude-sonnet-5", "claude-sonnet-5-5", "gpt-5.5", "gpt-5.6", "gpt-6-astra", "gpt-6-sol", "gpt-6.2-astra",
        "gpt-6.2-sol", "gpt-6.1-sol", "gpt-6.1-terra", "gpt-6-luna", "gpt-5.6-sol", "gpt-5.6-terra", "gpt-5.6-luna",
        "gemini-3.6-flash", "gemini-3.5-flash", "gemini-3.1-pro", "gemini-3-flash"];

    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct)
        => (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id)) ? Enumerable.Empty<Model>() : Models.Select(model => new Model
        {
            Id = model, Name = model == DefaultModel ? "Browser Use (project default)" : $"Browser Use / {model}",
            OwnedBy = "Browser Use", Type = "language", Tags = ["agent"]
        })).ToAsyncEnumerable();

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await foreach (var part in RunAsync(request, streaming: false, ct))
            if (part is ResponseCompleted { Response: { } result }) return result;
            else if (part is ResponseFailed { Response: { } failed }) return failed;
        throw new IOException("Browser Use did not return a terminal result.");
    }

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => RunAsync(request, streaming: true, ct);

    private async IAsyncEnumerable<ResponseStreamPart> RunAsync(ResponseRequest request, bool streaming, [EnumeratorCancellation] CancellationToken ct)
    {
        var key = RequiredKey(credentials, Id);
        var (body, files, workspace, session) = Prepare(request);
        using var client = clients.CreateClient(Id);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        var token = deadline.Token;
        if (files.Count > 0) await StageFilesAsync(client, key, body, files, workspace, token);
        var created = await SendAsync(client, key, HttpMethod.Post, "runs", token, body);
        var run = ReadId(created, "id") ?? throw new JsonException("Browser Use did not return a run ID.");
        var terminal = false;
        try
        {
            var sessionId = ReadId(created, "sessionId") ?? throw new JsonException("Browser Use did not return a session ID.");
            if (session is not null && session.SessionId != sessionId) throw new JsonException("Browser Use returned a different session.");
            var workspaceId = ReadId(created, "workspaceId") ?? workspace;
            var model = String(created, "model") ?? request.Model!;
            var writer = new AgentResponses(model, Id, $"resp_browseruse_{run:N}");
            var receiptId = ReceiptPrefix + run.ToString("N");
            var arguments = new { continuation = session is not null };
            var initial = new { runId = run, sessionId, workspaceId, status = String(created, "status") };
            var receiptIndex = writer.NextIndex;
            if (streaming)
            {
                yield return writer.Created();
                yield return writer.InProgress(initial);
                yield return writer.StartTool(new ResponseMcpCallItem { Id = receiptId, Name = SessionTool, ServerLabel = Id,
                    Arguments = JsonSerializer.Serialize(arguments, Json), Status = "in_progress" });
            }

            var events = new RunEvents(run);
            string status;
            do
            {
                var poll = await SendAsync(client, key, HttpMethod.Get, $"runs/{run:D}/status", token);
                status = ReadStatus(poll);
                terminal = IsTerminal(status);
                if (streaming || terminal)
                    await foreach (var activity in events.ReadAsync(client, key, streaming, token))
                        if (streaming)
                            foreach (var part in writer.Tool(activity)) yield return part;
                if (!terminal) await Task.Delay(PollInterval, token);
            } while (!terminal);

            var summary = await SendAsync(client, key, HttpMethod.Get, $"runs/{run:D}", token);
            status = ReadStatus(summary);
            if (!IsTerminal(status) || ReadId(summary, "id") != run || ReadId(summary, "sessionId") != sessionId)
                throw new JsonException("Browser Use returned an inconsistent run summary.");
            workspaceId = ReadId(summary, "workspaceId") ?? workspaceId;
            var artifacts = await ReadArtifactsAsync(client, key, workspaceId, events.BrowserId, Timestamp(summary, "createdAt"), token);
            var safeSummary = SafeSummary(summary, key);
            var proof = receipts?.Write(new(receiptId, sessionId, workspaceId));
            var receipt = AgentWireMetadata.Activity(Id, receiptId, SessionTool,
                JsonSerializer.SerializeToElement(new { runId = run, sessionId, workspaceId, status, receipt = proof }, Json), arguments);
            if (streaming) yield return writer.EndTool(receiptIndex, receipt);
            else writer.Add(receipt);

            var structured = Property(safeSummary, "output");
            var text = structured.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
                ? structured.ValueKind == JsonValueKind.String ? structured.GetString() : structured.GetRawText()
                : String(safeSummary, "result");
            if (!string.IsNullOrWhiteSpace(text))
            {
                if (streaming) foreach (var part in writer.Text(text)) yield return part;
                else writer.Add(writer.Message(text));
            }
            var metadata = new { runId = run, sessionId, workspaceId, browserId = events.BrowserId, status,
                raw = safeSummary, files = artifacts, missingFileIds = Safe(Property(created, "missingFileIds"), key),
                skippedVaultItems = Safe(Property(created, "skippedVaultItems"), key) };
            var usage = Usage(summary);
            var finished = status == "completed" ? (ResponseStreamPart)writer.Finished(metadata, usage)
                : writer.Failed(metadata, String(safeSummary, "error") ?? $"Browser Use run {status}.", usage);
            var result = finished is ResponseCompleted complete ? complete.Response! : ((ResponseFailed)finished).Response!;
            if (Timestamp(summary, "updatedAt") is { } ended && status == "completed") result.CompletedAt = ended.ToUnixTimeSeconds();
            if (ReportedProviderCost.Amount(Property(summary, "totalCostUsd")) is { } cost)
                result.Metadata = new() { ["gateway"] = ReportedProviderCost.Gateway(default, cost) };
            yield return finished;
        }
        finally
        {
            if (!terminal)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await SendAsync(client, key, HttpMethod.Post, $"runs/{run:D}/cancel", cleanup.Token); }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException) { }
            }
        }
    }

    private static async Task<JsonElement> SendAsync(HttpClient client, string key, HttpMethod method, string path, CancellationToken ct, object? body = null)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add(KeyHeader, key);
        request.Headers.Accept.ParseAdd("application/json");
        if (body is not null) request.Content = JsonContent.Create(body, options: Json);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
        // V4 validation errors can include the submitted value (including inline secrets).
        if (!response.IsSuccessStatusCode) throw new HttpRequestException($"Browser Use API returned HTTP {(int)response.StatusCode}.", null, response.StatusCode);
        var value = await NativeHttp.ReadAsync<JsonElement>(response, Json, limit.Token);
        return value.ValueKind == JsonValueKind.Object ? value : throw new JsonException("Invalid Browser Use API response.");
    }

    private static JsonElement Safe(JsonElement value, string key) => NativeMediaOptions.SafeResult(AgentWireMetadata.Safe(value), key);

    private static JsonElement SafeSummary(JsonElement value, string key)
    {
        // Do not echo unneeded request text or write-only fields from future run summary versions.
        string[] omit = ["task", "secretBindings", "secretRequests", "browserSettings", "cdpUrl", "liveUrl"];
        return Safe(JsonSerializer.SerializeToElement(value.EnumerateObject().Where(field => !omit.Contains(field.Name, StringComparer.OrdinalIgnoreCase))
            .ToDictionary(field => field.Name, field => field.Value), Json), key);
    }

    private static Guid? ReadId(JsonElement value, string name) => Guid.TryParseExact(String(value, name), "D", out var id) && id != Guid.Empty ? id : null;
    private static DateTimeOffset? Timestamp(JsonElement value, string name) => DateTimeOffset.TryParse(String(value, name), CultureInfo.InvariantCulture,
        DateTimeStyles.AssumeUniversal, out var date) ? date : null;
    private static string ReadStatus(JsonElement value) => String(value, "status") is ("queued" or "dispatching" or "running" or "completed" or "failed" or "cancelled") and var status
        ? status : throw new JsonException("Invalid Browser Use run status.");
    private static bool IsTerminal(string status) => status is "completed" or "failed" or "cancelled";
    private static ResponseUsage? Usage(JsonElement value)
    {
        if (Number(Property(value, "totalInputTokens")) is not (>= 0 and <= int.MaxValue and var input)
            || Number(Property(value, "totalOutputTokens")) is not (>= 0 and <= int.MaxValue and var output)) return null;
        return new() { InputTokens = (int)input, OutputTokens = (int)output, TotalTokens = input + output <= int.MaxValue ? (int)(input + output) : null };
    }
}
