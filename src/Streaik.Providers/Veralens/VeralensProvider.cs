using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Catalog;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.Veralens;

public static class VeralensRegistration
{
    public static IServiceCollection AddVeralens(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, VeralensProvider.Id, "https://veralens.ai/api/v1/");
        return services.AddProvider<VeralensProvider>(VeralensProvider.Id);
    }
}

internal sealed class VeralensProvider(IHttpClientFactory clients, IProviderCredentials credentials, TimeProvider? timeProvider = null)
    : IModelListingProvider, IChatCompletionsProvider, INativeChatOptionsProvider
{
    internal const string Id = "veralens";
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2.5);
    private static readonly TimeSpan JobBudget = TimeSpan.FromMinutes(5);
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    public bool UsesScopedChatOptions => true;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        if (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id))) yield break;
        foreach (var model in ProviderCatalog.ReadModels(Id)?.Deserialize<ModelResponse>(Json)?.Data ?? [])
        {
            ct.ThrowIfCancellationRequested();
            model.Id = model.Id[(Id.Length + 1)..];
            yield return model;
        }
    }

    public async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Tools?.Any() == true || request.Functions?.Any() == true || request.FunctionCall is not null || request.NumberOfChoices is > 1
            || request.Messages.Any(message => message.Role is not ("user" or "assistant" or "system" or "developer")))
            throw new ProviderRequestException("Veralens extraction does not accept tools or multiple choices.", 422);

        var options = NativeDocumentChat.Options(request, Id, ["engine", "sources", "webhook_url"]);
        if (options.Keys.Any(name => name is not ("schema" or "target" or "global_prompt")))
            throw new ProviderRequestException("Veralens chat options support schema, target, and global_prompt.", 422);
        var target = OutputTarget(request.ResponseFormat, options);
        var sources = Sources(NativeDocumentChat.LatestUser(request));
        if (sources.Count == 0) throw new ProviderRequestException("Veralens requires text or an inline attachment.", 422);
        Set(options, "sources", sources);
        Set(options, "engine", request.Model);
        if (!options.ContainsKey("global_prompt"))
        {
            var prompt = string.Join("\n\n", request.Messages.Where(message => message.Role is "system" or "developer")
                .Select(message => NativeTextTask.Text(message.Content)).Where(text => !string.IsNullOrWhiteSpace(text)));
            if (prompt.Length > 0) Set(options, "global_prompt", prompt);
        }

        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var job = SafeResult(await RunJobAsync(client, NativeHttp.Bearer(key), options, headers, key, ct), key);
        if (String(job, "target") != target || String(job, "model") is not { Length: > 0 } model || String(job, "output") is not { } output)
            throw new JsonException("Veralens returned an invalid completed extraction.");
        using var parsed = JsonDocument.Parse(output);
        var value = parsed.RootElement;
        var text = target == "json" && value.ValueKind == JsonValueKind.Object ? value.GetRawText()
            : target != "json" && value.ValueKind == JsonValueKind.String ? value.GetString()!
            : throw new JsonException("Veralens returned output that does not match the extraction target.");

        var usage = Property(job, "usage");
        var input = Count(usage, "inputTokens");
        var tokens = Count(usage, "outputTokens");
        var cost = Property(usage, "cost");
        if (cost.ValueKind != JsonValueKind.Number || !cost.TryGetDecimal(out var usd) || usd < 0 || (long)input + tokens > int.MaxValue)
            throw new JsonException("Veralens returned invalid settled usage.");
        var result = NativeTextTask.Result(model, Id, text, new { job });
        result.Usage = new() { PromptTokens = input, CompletionTokens = tokens, TotalTokens = input + tokens,
            AdditionalProperties = new() { ["cost"] = cost } };
        return result;
    }

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        yield return NativeTextTask.Completed(await CompleteChatAsync(request, headers, ct));
    }

    private static string OutputTarget(ChatCompletionResponseFormat? format, Dictionary<string, JsonElement> options)
    {
        var schema = options.GetValueOrDefault("schema");
        if (format is ChatCompletionResponseFormatJsonSchema structured)
        {
            if (schema.ValueKind != JsonValueKind.Undefined || structured.JsonSchema?.Schema is not { ValueKind: JsonValueKind.Object } supplied)
                throw new ProviderRequestException("Supply a single JSON Schema object for Veralens extraction.", 422);
            options["schema"] = schema = supplied;
        }
        if (schema.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Object))
            throw new ProviderRequestException("Veralens schema must be a JSON Schema object.", 422);
        var json = schema.ValueKind == JsonValueKind.Object || format is ChatCompletionResponseFormatJsonObject;
        var requested = options.GetValueOrDefault("target");
        var target = requested.ValueKind == JsonValueKind.Undefined ? (json ? "json" : "markdown")
            : requested.ValueKind == JsonValueKind.String ? requested.GetString() : null;
        if (target is not ("markdown" or "plaintext" or "json") || json && target != "json"
            || format is ChatCompletionResponseFormatText && target == "json")
            throw new ProviderRequestException("Veralens target must match the requested output format.", 422);
        Set(options, "target", target);
        return target;
    }

    private static List<Source> Sources(ChatMessageContent content)
    {
        if (content.Text is { } text) return string.IsNullOrWhiteSpace(text) ? [] : [new("text", text)];
        var sources = new List<Source>();
        foreach (var part in content.Parts ?? [])
        {
            if (part is ChatMessageTextPart partText)
            {
                if (!string.IsNullOrWhiteSpace(partText.Text)) sources.Add(new("text", partText.Text));
            }
            else if (part is ChatMessageFilePart or ChatMessageImagePart)
            {
                var file = NativeDocumentChat.ReadFile(part, sources.Count, allowUrl: false);
                var mediaType = file.MediaType!;
                sources.Add(new(mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ? "image" : "document",
                    $"data:{mediaType};base64,{file.Base64}"));
            }
            else throw new ProviderRequestException("Veralens only accepts text, inline images, and inline documents.", 422);
        }
        return sources;
    }

    private async Task<JsonElement> RunJobAsync(HttpClient client, Action<HttpRequestHeaders> auth, Dictionary<string, JsonElement> options,
        IReadOnlyDictionary<string, string> headers, string key, CancellationToken ct)
    {
        using var deadline = new CancellationTokenSource(JobBudget, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var token = linked.Token;
        string? id = null;
        try
        {
            JsonElement job;
            // Never retry the POST: a successful submission places a balance hold.
            using (var submit = NativeHttp.Post("jobs/create", options, auth, headers, Json, "application/json"))
                job = await SendAsync(submit);
            id = String(job, "id");
            if (id is not { Length: > 0 and <= 200 } || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                throw new JsonException("Veralens returned an invalid job ID.");

            var delay = PollInterval;
            while (String(job, "status") == "pending")
            {
                await Task.Delay(delay, clock, token);
                using var poll = new HttpRequestMessage(HttpMethod.Get, $"jobs/{id}/get");
                auth(poll.Headers);
                try { job = await SendAsync(poll); }
                catch (UpstreamHttpException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    delay = RetryConditionHeaderValue.TryParse(ex.RetryAfter, out var hint)
                        ? hint.Delta ?? (hint.Date.GetValueOrDefault() - clock.GetUtcNow()) : PollInterval;
                    if (delay < PollInterval) delay = PollInterval;
                    // Bound the timer by the request budget without retrying before the upstream window ends.
                    if (delay > JobBudget) delay = JobBudget;
                    continue;
                }
                if (String(job, "id") != id) throw new JsonException("Veralens returned a mismatched job ID.");
                delay = PollInterval;
            }
            if (String(job, "status") == "failed")
            {
                var reason = String(Property(job, "meta"), "errorCode");
                var diagnostic = ProviderErrorText.Sanitize($"Veralens job {id} failed; the balance hold was refunded."
                    + (reason is null ? "" : $" {reason}"), [key]);
                throw new UpstreamHttpException(HttpStatusCode.BadGateway, diagnostic ?? "Veralens extraction failed; the balance hold was refunded.");
            }
            if (String(job, "status") != "completed") throw new JsonException("Veralens returned an unknown job status.");
            return job;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new ProviderRequestException(id is null ? "Veralens submission timed out." : $"Veralens job {id} did not finish within the request budget.", 504);
        }

        async Task<JsonElement> SendAsync(HttpRequestMessage request)
        {
            using var response = await NativeHttp.SendAsync(client, request, token, errorCode: body => ProviderErrorText.ReadString(Property(body, "error_code")));
            var envelope = await NativeHttp.ReadAsync<JsonElement>(response, Json, token);
            if (String(envelope, "status") != "success" || Property(envelope, "data") is not { ValueKind: JsonValueKind.Object } data)
                throw new JsonException("Veralens returned an invalid job envelope.");
            return data;
        }
    }

    private static int Count(JsonElement usage, string name) => Property(usage, name) is { ValueKind: JsonValueKind.Number } value
        && value.TryGetInt32(out var count) && count >= 0 ? count : throw new JsonException($"Veralens returned invalid {name} usage.");

    private sealed record Source(string Type, string Data);
}
