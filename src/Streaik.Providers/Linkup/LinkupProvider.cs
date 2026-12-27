using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.Linkup;

public static class LinkupRegistration
{
    public static IServiceCollection AddLinkup(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, LinkupProvider.Id, "https://api.linkup.so/v1/");
        return services.AddProvider<LinkupProvider>(LinkupProvider.Id);
    }
}

internal sealed class LinkupProvider(IHttpClientFactory clients, IProviderCredentials credentials, TimeProvider? timeProvider = null)
    : IModelListingProvider, IChatCompletionsProvider, INativeChatOptionsProvider
{
    internal const string Id = "linkup";
    internal const string ProgressKey = "linkup_research_task";
    private const string Research = "research";
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private static readonly TimeSpan JobBudget = TimeSpan.FromMinutes(30);
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase)
        { "q", "model", "input", "messages", "stream", "stream_options", "tools", "tool_choice", "response_format", "id", "status" };

    public bool UsesScopedChatOptions => true;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        if (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id))) yield break;
        ct.ThrowIfCancellationRequested();
        yield return new() { Id = Research, Type = "language", OwnedBy = "Linkup", Name = "Linkup Research",
            Description = "Performs comprehensive web research." };
    }

    public async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        ChatCompletion? result = null;
        await foreach (var job in RunAsync(request, headers, ct))
            if (job.Completed) result = Result(request.Model, job);
        return result ?? throw new JsonException("Linkup did not return a completed research task.");
    }

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var job in RunAsync(request, headers, ct))
        {
            if (job.Completed) yield return NativeTextTask.Completed(Result(request.Model, job));
            else yield return new() { Id = job.Id, Model = request.Model, Created = job.Created, Choices = [],
                AdditionalProperties = new() { [ProgressKey] = job.Task } };
        }
    }

    private async IAsyncEnumerable<ResearchState> RunAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (request.Model != Research) throw new ProviderRequestException("Linkup supports the research model.", 422);
        var payload = Payload(request);
        var structured = StringOption(payload, "outputType") == "structured";
        var key = RequiredKey(credentials, Id);
        var auth = NativeHttp.Bearer(key);
        using var client = clients.CreateClient(Id);
        using var deadline = new CancellationTokenSource(JobBudget, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var token = linked.Token;
        var task = await WithinBudget(() => NativeHttp.PostAsync<Dictionary<string, JsonElement>, JsonElement>(client, Research, payload, auth, headers, Json, token));
        var id = String(task, "id");
        if (id is not { Length: > 0 and <= 200 } || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new JsonException("Linkup returned an invalid research task ID.");
        var created = DateTimeOffset.TryParse(String(task, "createdAt"), out var stamp) ? stamp.ToUnixTimeSeconds() : clock.GetUtcNow().ToUnixTimeSeconds();
        var status = Status(task);
        if (status != "completed") yield return new(id, created, SafeResult(task, key), structured, false);

        var delay = TimeSpan.FromSeconds(2);
        while (status != "completed")
        {
            task = await WithinBudget(() => NativeHttp.GetAsync<JsonElement>(client, $"{Research}/{id}", auth, token));
            if (String(task, "id") is { } returned && returned != id) throw new JsonException("Linkup returned a different research task.");
            status = Status(task);
            if (status != "completed")
            {
                await WithinBudget(async () => { await Task.Delay(delay, clock, token); return true; });
                delay = TimeSpan.FromSeconds(Math.Min(10, delay.TotalSeconds * 2));
            }
        }
        yield return new(id, created, SafeResult(task, key), structured, true);

        string Status(JsonElement state)
        {
            var value = String(state, "status")?.ToLowerInvariant() ?? throw new JsonException("Linkup returned no research task status.");
            if (value is "failed" or "cancelled" or "canceled" or "expired")
                throw new UpstreamHttpException(System.Net.HttpStatusCode.BadGateway,
                    ProviderErrorText.Sanitize(String(state, "error") ?? ProviderErrorText.FromJson(state), [key]) ?? "Linkup research did not complete.");
            return value;
        }

        async Task<T> WithinBudget<T>(Func<Task<T>> action)
        {
            try { return await action(); }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
            { throw new UpstreamHttpException(System.Net.HttpStatusCode.GatewayTimeout, "Linkup research did not complete within the gateway wait limit."); }
        }
    }

    private static Dictionary<string, JsonElement> Payload(ChatCompletionOptions request)
    {
        if (request.Tools?.Any() == true || request.Functions?.Any() == true || request.FunctionCall is not null || request.NumberOfChoices is > 1
            || request.ToolChoiceOption is not (null or ChatCompletionToolChoiceMode { Mode: "none" })
            || request.Messages.Any(message => message.Role is not ("user" or "assistant" or "system" or "developer")))
            throw new ProviderRequestException("Linkup research does not accept chat tools or multiple choices.", 422);
        var query = request.Messages.Where(message => message.Role == "user").Reverse()
            .Select(message => message.Content.Text ?? string.Join('\n', (message.Content.Parts ?? []).Select(part => part is ChatMessageTextPart text
                ? text.Text : throw new ProviderRequestException("Linkup research requires text input.", 422)).Where(text => !string.IsNullOrWhiteSpace(text))))
            .FirstOrDefault(text => !string.IsNullOrWhiteSpace(text));
        if (query is null) throw new ProviderRequestException("Linkup research requires a nonempty user query.");

        var payload = Read(Id, request.AdditionalProperties, Controls, legacyMetadata: true);
        Set(payload, "q", query);
        if (!payload.ContainsKey("mode")) Set(payload, "mode", "Auto");
        if (!payload.ContainsKey("reasoningDepth")) Set(payload, "reasoningDepth", "L");
        if (request.ResponseFormat is ChatCompletionResponseFormatJsonSchema { JsonSchema.Schema: { ValueKind: JsonValueKind.Object } schema })
        {
            Set(payload, "structuredOutputSchema", schema.GetRawText());
            Set(payload, "outputType", "structured");
        }
        else if (request.ResponseFormat is ChatCompletionResponseFormatJsonSchema)
            throw new ProviderRequestException("Linkup requires a JSON object schema for structured output.");
        else if (!payload.ContainsKey("outputType"))
            Set(payload, "outputType", payload.ContainsKey("structuredOutputSchema") || request.ResponseFormat is ChatCompletionResponseFormatJsonObject
                ? "structured" : "sourcedAnswer");
        return payload;
    }

    private static ChatCompletion Result(string model, ResearchState job)
    {
        var output = Property(job.Task, "output");
        if (output.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) throw new JsonException("Linkup returned no research output.");
        var text = output.ValueKind == JsonValueKind.String ? output.GetString()!
            : job.Structured ? output.GetRawText() : String(output, "answer") ?? output.GetRawText();
        var result = NativeTextTask.Result(model, Id, text, job.Task);
        result.Id = job.Id;
        result.Created = job.Created;
        if (!job.Structured)
            result.Choices.Single().Message.Annotations = Array(Property(output, "sources"))
                .Select(raw => (Raw: raw, Url: String(raw, "url")))
                .Where(source => Uri.TryCreate(source.Url, UriKind.Absolute, out var url) && url.Scheme is "https" or "http" && url.UserInfo.Length == 0)
                .DistinctBy(source => source.Url, StringComparer.OrdinalIgnoreCase)
                .Select(source => new ChatCompletionAnnotation { UrlCitation = new() { Url = source.Url!, Title = String(source.Raw, "name") ?? source.Url!,
                    StartIndex = 0, EndIndex = text.Length }, AdditionalProperties = Metadata(Id, source.Raw) }).ToArray();
        return result;
    }

    private sealed record ResearchState(string Id, long Created, JsonElement Task, bool Structured, bool Completed);
}
