using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.Zoom;

public static class ZoomRegistration
{
    public static IServiceCollection AddZoom(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ZoomProvider.Id, "https://api.zoom.us/v2/aiservices/");
        return services.AddProvider<ZoomProvider>(ZoomProvider.Id);
    }
}

internal sealed partial class ZoomProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IChatCompletionsProvider, INativeChatOptionsProvider
{
    internal const string Id = "zoom";
    private static readonly HashSet<string> SummaryControls = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "input", "messages", "text", "prompt", "stream", "stream_options", "tools", "tool_choice", "max_tokens",
        "max_completion_tokens", "max_output_tokens", "temperature", "top_p", "instructions", "response_format", "store", "background"
    };

    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct) => StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct);

    public async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Model != "summarizer") throw new ProviderRequestException("Zoom chat supports the summarizer model only.", 422);
        NativeTextTask.Validate(request);
        if (request.Messages.Any(message => message.Role is not ("user" or "assistant") || message.ToolCalls?.Any() == true || message.ToolCallId is not null)
            || request.ToolChoice is not null || request.ParallelToolCalls is not null || request.Temperature is not null || request.TopP is not null
            || request.MaxTokens is not null || request.MaxCompletionTokens is not null || request.NumberOfChoices is > 1
            || request.ReasoningEffort is not null || request.Stop is not null || request.ResponseFormat is not null || request.Store == true)
            throw new ProviderRequestException("Zoom Summarizer does not support instructions, tools, sampling, output-token limits or response formatting.", 422);

        var transcript = request.Messages.Select(message => (message.Role, Text: message.Content.Text
            ?? string.Join('\n', (message.Content.Parts ?? []).Select(part => part is ChatMessageTextPart textPart ? textPart.Text
                : throw new ProviderRequestException("Zoom Summarizer accepts text input only.", 422)))))
            .LastOrDefault(message => message.Role == "user").Text;
        if (string.IsNullOrWhiteSpace(transcript) || Encoding.UTF8.GetByteCount(transcript) > 96 * 1024)
            throw new ProviderRequestException("Zoom Summarizer requires nonempty transcript text of at most 96 KiB in the latest user message.");

        var options = Read(Id, request.AdditionalProperties, SummaryControls, legacyMetadata: true);
        var payload = new Dictionary<string, object> { ["input"] = new { text = transcript } };
        if (options.Remove("reference_id", out var reference))
        {
            if (reference.ValueKind != JsonValueKind.String) throw new ProviderRequestException("Zoom reference_id must be a string.");
            payload["reference_id"] = reference;
        }
        var config = Config(options, SummaryControls);
        config.TryAdd("summary_type", JsonSerializer.SerializeToElement("CONVERSATION"));
        config.TryAdd("task", JsonSerializer.SerializeToElement("full_summary"));
        config.TryAdd("output_format", JsonSerializer.SerializeToElement("text"));
        var task = OptionText(config, "task");
        if (task is not ("full_summary" or "recap" or "action_items" or "summary")
            || !string.Equals(OptionText(config, "summary_type"), "CONVERSATION", StringComparison.OrdinalIgnoreCase)
            || OptionText(config, "output_format") != "text")
            throw new ProviderRequestException("Zoom Summarizer supports CONVERSATION, a supported summary task, and text output.", 422);
        _ = OptionText(config, "language");
        payload["config"] = config;

        var (body, _) = await SendAsync("summarizer/summarize", payload, headers, ct);
        var requestId = RequiredString(body, "request_id");
        _ = RequiredString(body, "model");
        if (String(body, "task") != task) throw new JsonException("Zoom returned a different summarization task.");
        var result = Property(body, "result");
        var text = String(result, task == "summary" ? "summary_text" : task) ?? RequiredString(result, "text");
        if (string.IsNullOrWhiteSpace(text)) throw new JsonException("Zoom returned an empty summary.");
        var usage = Property(body, "usage");
        _ = NonnegativeInteger(usage, "input_units");
        _ = NonnegativeInteger(usage, "output_units");
        if (String(usage, "unit_type") != "characters") throw new JsonException("Zoom Summarizer usage must be measured in characters.");
        // Character counts belong in the raw metadata, not in token counters.
        var completion = NativeTextTask.Result(request.Model, Id, text, body);
        completion.Id = requestId;
        return completion;
    }

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await CompleteChatAsync(request, headers, ct);
        ct.ThrowIfCancellationRequested();
        yield return NativeTextTask.Completed(result);
    }

    private async Task<(JsonElement Body, Dictionary<string, string?> Headers)> SendAsync(string path, object payload,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct, bool decisions = false)
    {
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, path, payload,
            decisions ? h => h.Add("x-api-key", key) : NativeHttp.Bearer(key), headers, Json, ct);
        if (body.ValueKind != JsonValueKind.Object) throw new JsonException("Expected a Zoom JSON object.");
        return (SafeResult(body, key), NativeHttp.SafeResponseMetadataHeaders(upstream));
    }

    private static Dictionary<string, JsonElement> Config(Dictionary<string, JsonElement> options, IReadOnlySet<string> reserved)
    {
        if (!options.Remove("config", out var config)) return options;
        if (config.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("Zoom config must be an object.");
        var native = ReadScoped(Id, new Dictionary<string, JsonElement> { [Id] = config }, reserved);
        foreach (var (name, value) in native) options[name] = value;
        return options;
    }

    private static string? OptionText(Dictionary<string, JsonElement> options, string name)
        => !options.TryGetValue(name, out var value) ? null : value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString() : throw new ProviderRequestException($"Zoom {name} must be a nonempty string.");

    private static string RequiredString(JsonElement body, string name)
        => String(body, name) is { } text && !string.IsNullOrWhiteSpace(text) ? text : throw new JsonException($"Zoom requires '{name}'.");

    private static int NonnegativeInteger(JsonElement body, string name) => Decisions.DecisionResults.Integer(body, name);
}
