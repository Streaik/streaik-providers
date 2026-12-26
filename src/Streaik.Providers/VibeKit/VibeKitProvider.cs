using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.VibeKit;

public static class VibeKitRegistration
{
    public static IServiceCollection AddVibeKit(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, VibeKitProvider.Id, "https://vibekit.bot/api/v1/");
        return services.AddProvider<VibeKitProvider>(VibeKitProvider.Id);
    }
}

internal sealed class VibeKitProvider(IHttpClientFactory clients, IProviderCredentials credentials, ISessionAgentReceipts? protection = null)
    : SessionAgentWire(Id, "VibeKit", TaskTool, ReceiptPrefix, clients, credentials, protection)
{
    internal const string Id = "vibekit", TaskTool = "vibekit_task", ReceiptPrefix = "vibekit-task-";
    private const string ModelId = "Agent";
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "messages", "stream", "tools", "tool_choice", "taskId", "task_id", "receipt", "session_id", "status", "raw" };

    protected override bool IsSessionModel(string model) => model.Equals(ModelId, StringComparison.OrdinalIgnoreCase);
    protected override bool CanResumeModel(SessionAgentReference reference, string model) => IsSessionModel(reference.Model) && IsSessionModel(model);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in base.ListModelsAsync(ct))
        {
            model.Id = ModelId;
            model.Name = "VibeKit Agent";
            yield return model;
        }
    }

    public override async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (request.PreviousResponseId is not null || request.Conversation is not null || request.Background == true || request.Store == true)
            throw new ProviderRequestException("VibeKit uses task receipts and native project IDs, not stored Responses.", 422);
        if (request.Text is { } config && String(Property(Element(config), "format"), "type") is { } format && format != "text")
            throw new ProviderRequestException("VibeKit does not support a structured output format.", 422);
        var (previous, text, replies) = ReadInput(request);
        if (replies.Length != 0) throw new ProviderRequestException("VibeKit does not accept tool approval replies.", 422);
        var fields = NativeMediaOptions.Read(Id, request.AdditionalProperties, Reserved, legacyMetadata: true);
        var resume = previous is not null && text is null && !fields.ContainsKey("prompt");
        var savedProject = previous?.State is { ValueKind: JsonValueKind.String } state ? state.GetString() : null;
        var project = resume ? savedProject : ReadOption("projectId") ?? savedProject;
        if (previous?.Active == true && !resume)
            throw new ProviderRequestException("Poll the active VibeKit task before submitting another prompt.", 422);
        if (!resume)
        {
            text ??= ReadOption("prompt");
            if (string.IsNullOrWhiteSpace(text)) throw new ProviderRequestException("VibeKit requires a task prompt.");
            NativeMediaOptions.Set(fields, "prompt", string.IsNullOrWhiteSpace(request.Instructions) ? text : request.Instructions + "\n\n" + text);
            if (project is not null) NativeMediaOptions.Set(fields, "projectId", project);
        }

        var key = Key();
        var auth = NativeHttp.Bearer(key);
        using var client = Client();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        var token = deadline.Token;
        var snapshot = resume ? await GetStatus(previous!.Session, token)
            : (await NativeHttp.PostJsonAsync(client, "task", fields, auth, headers, Json, token)).Body;
        var task = String(snapshot, "taskId") ?? (resume ? previous!.Session : null);
        if (!Identifier(task) || task!.Contains(key, StringComparison.Ordinal) || resume && task != previous!.Session)
            throw new JsonException("VibeKit returned an invalid task ID.");

        var writer = new AgentResponses(request.Model!, Id);
        yield return writer.Created();
        var metadata = StatusMetadata();
        var status = String(snapshot, "status")?.ToLowerInvariant();
        if (!Terminal(status))
        {
            foreach (var part in writer.Tool(TaskReceipt(active: true))) yield return part;
            while (!Terminal(status))
            {
                yield return writer.InProgress(metadata, includeOutput: false);
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), token);
                    snapshot = await GetStatus(task!, token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested) { break; }
                status = String(snapshot, "status")?.ToLowerInvariant();
                metadata = StatusMetadata();
            }
        }
        if (!Terminal(status))
        {
            yield return writer.Incomplete(writer.Result("incomplete", metadata));
            yield break;
        }
        foreach (var part in writer.Tool(TaskReceipt(active: false))) yield return part;
        if (status != "complete")
        {
            var raw = metadata["raw"];
            yield return writer.Failed(metadata, ProviderErrorText.FromJson(raw) ?? "VibeKit task failed.");
            yield break;
        }

        var summary = String(Property(metadata["raw"], "result"), "summary") ?? String(metadata["raw"], "stageMessage") ?? "Task completed.";
        var sources = new[] { ("repo_url", "Repository"), ("deploy_url", "Deployment") }
            .Select(link => WebTaskInput.HttpUrl(String(metadata, link.Item1)) is { } url ? WebTaskInput.Citation(url, link.Item2, 0, summary.Length) : null)
            .OfType<object>().ToArray();
        foreach (var part in writer.Text(summary, sources)) yield return part;
        yield return writer.Finished(metadata);

        string? ReadOption(string name) => fields.TryGetValue(name, out var value) && value.ValueKind != JsonValueKind.Null
            ? value.ValueKind == JsonValueKind.String ? value.GetString() : throw new ProviderRequestException($"VibeKit {name} must be a string.") : null;

        async Task<JsonElement> GetStatus(string id, CancellationToken cancellation)
        {
            var poll = await NativeHttp.GetAsync<JsonElement>(client, "task/" + Uri.EscapeDataString(id), auth, cancellation);
            if (poll.ValueKind != JsonValueKind.Object || Property(poll, "taskId").ValueKind != JsonValueKind.Undefined && String(poll, "taskId") != id)
                throw new JsonException("VibeKit returned a status for a different task.");
            return poll;
        }

        Dictionary<string, JsonElement> StatusMetadata()
        {
            var raw = Safe(snapshot, key);
            var result = Property(raw, "result");
            project = String(snapshot, "projectId") ?? project;
            return new()
            {
                ["task_id"] = Element(task), ["project_id"] = Element(String(raw, "projectId") ?? (project is null ? null : Redact(project, key))),
                ["status"] = Element(String(raw, "status")), ["raw"] = raw,
                ["repo_url"] = Element(String(raw, "repoUrl") ?? String(result, "commitUrl")),
                ["deploy_url"] = Element(String(raw, "deployUrl") ?? String(result, "deployUrl"))
            };
        }

        ResponseMcpCallItem TaskReceipt(bool active)
        {
            var (receipt, signed) = Receipt(task!, null, active, model: ModelId, state: project is null ? null : Element(project));
            var output = new Dictionary<string, JsonElement>(metadata)
                { ["session_id"] = Element(task), ["receipt"] = Element(signed), ["active"] = Element(active) };
            receipt.Output = Element(output);
            return receipt;
        }
    }

    private static bool Terminal(string? status) => status is "complete" or "error" or "failed" or "cancelled" or "canceled";
    private static string? String(Dictionary<string, JsonElement> values, string name)
        => values.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static string? String(JsonElement value, string name) => MediaHttp.String(value, name);
}
