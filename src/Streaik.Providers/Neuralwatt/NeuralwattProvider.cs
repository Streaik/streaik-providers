using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class NeuralwattRegistration
{
    public static IServiceCollection AddNeuralwatt(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, NeuralwattProvider.Id, "https://api.neuralwatt.com/v1/");
        return services.AddProvider<NeuralwattProvider>(NeuralwattProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class NeuralwattProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IMessagesProvider, IResponsesProvider
{
    internal const string Id = "neuralwatt";
    public bool UsesScopedChatOptions => true;
    protected override bool AcceptChatOptionEnvelopes => true;
    protected override Action<object, HttpResponseMessage> ObserveTextResponse => Observe;
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01",
        providerOptionsEnvelope: true, requireTerminalEvent: true, observe: Observe, prepare: Stateless);

    private static void Stateless(string path, Dictionary<string, JsonElement> payload)
    {
        if (path != "responses") return;
        if (payload.TryGetValue("previous_response_id", out var previous) && previous.ValueKind != JsonValueKind.Null)
            throw new ProviderRequestException("Replay the full input instead of chaining Neuralwatt responses.", 422);
        payload["store"] = JsonSerializer.SerializeToElement(false);
    }

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamResponseAsync(request, headers, ct);

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateMessageAsync(request, headers, ct);

    public async IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        var payload = NativeOptionsPayload.Build(request, Id, MessagesJson.Default, true, mediaOptions: true);
        using var message = NativeHttp.Post("messages", payload, ChatAuth(), headers, MessagesJson.Default, "text/event-stream");
        if (!message.Headers.Contains("anthropic-version")) message.Headers.Add("anthropic-version", "2023-06-01");
        using var response = await NativeHttp.SendAsync(client, message, ct);
        var comments = new Measurements();
        await foreach (var frame in NativeHttp.ReadSseFramesAsync(response, ct, observeComment: comments.Read))
        {
            var part = JsonSerializer.Deserialize<MessageStreamPart>(frame.Data, MessagesJson.Default) ?? throw new JsonException("Missing Neuralwatt Messages event.");
            if (part.Message is { } start) start.Metadata = Billing(start.Metadata, null);
            var stop = part.Type == "message_stop";
            if (stop) part.AdditionalProperties = comments.Merge(part.AdditionalProperties);
            part.Metadata = Billing(part.Metadata, stop ? comments.Cost : null);
            yield return part;
            if (stop || part.Type == "error") yield break;
        }
        throw new IOException("The Neuralwatt Messages stream ended without a terminal event.");
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        PrepareCompatibleRequest(request);
        using var message = NativeHttp.Post(ChatEndpointFor(request.Model), BuildCompatiblePayload(request, true), ChatAuth(), headers, Json, "text/event-stream");
        using var response = await NativeHttp.SendAsync(client, message, ct);

        // The billable total is a separate SSE comment, normally following the native usage frame.
        var comments = new Measurements();
        ChatCompletionUpdate? pending = null;
        var terminal = false;
        await foreach (var frame in NativeHttp.ReadSseFramesAsync(response, ct, observeComment: comments.Read))
        {
            if (frame.Data == "[DONE]") { terminal = true; break; }
            var part = JsonSerializer.Deserialize<ChatCompletionUpdate>(frame.Data, Json) ?? throw new JsonException("Missing Neuralwatt chat event.");
            if (part.AdditionalProperties?.GetValueOrDefault("metadata") is { ValueKind: JsonValueKind.Object } meta)
                part.AdditionalProperties["metadata"] = JsonSerializer.SerializeToElement(Billing(meta.Deserialize<Dictionary<string, JsonElement>>(), null));
            if (pending is not null) { yield return pending; pending = null; }
            if (part.AdditionalProperties?.ContainsKey("error") == true) { yield return part; yield break; }
            var finished = part.Choices?.Any(choice => choice.FinishReason is not null) == true;
            terminal |= finished;
            if (part.Usage is not null || finished) pending = part;
            else yield return part;
        }
        if (!terminal) throw new IOException("The Neuralwatt stream ended without a terminal event.");
        if (pending is not null)
        {
            pending.AdditionalProperties = ReportedProviderCost.Chat(comments.Merge(pending.AdditionalProperties), comments.Cost);
            yield return pending;
        }
    }

    private static decimal? RequestCost(Dictionary<string, JsonElement>? fields)
        => ReportedProviderCost.Amount(Property(fields?.GetValueOrDefault("cost") ?? default, "request_cost_usd"));

    // The upstream can echo arbitrary caller metadata. Only its separate billing block is authoritative.
    private static Dictionary<string, JsonElement>? Billing(Dictionary<string, JsonElement>? metadata, decimal? cost)
    {
        if (metadata?.Remove("gateway", out var prior) == true && prior.ValueKind == JsonValueKind.Object)
        {
            var gateway = prior.Deserialize<Dictionary<string, JsonElement>>()!;
            gateway.Remove("cost");
            if (gateway.Count > 0) metadata["gateway"] = JsonSerializer.SerializeToElement(gateway);
        }
        return ReportedProviderCost.Attach(metadata, cost);
    }

    private static void Observe(object value, HttpResponseMessage response)
    {
        switch (value)
        {
            case ChatCompletion chat:
                chat.Metadata?.Remove("gateway");
                chat.MetadataExtensions = Billing(chat.MetadataExtensions, RequestCost(chat.AdditionalProperties));
                break;
            case MessagesResponse message:
                message.Metadata = Billing(message.Metadata, RequestCost(message.AdditionalProperties));
                break;
            case ResponseResult result: ObserveResponse(result); break;
            case ResponseCompleted completed: ObserveResponse(completed.Response); break;
            case ResponseIncompleteEvent incomplete: ObserveResponse(incomplete.Response); break;
            case ResponseCreated created: ObserveResponse(created.Response, terminal: false); break;
            case ResponseInProgress progress: ObserveResponse(progress.Response, terminal: false); break;
            case ResponseQueuedEvent queued: ObserveResponse(queued.Response, terminal: false); break;
            case ResponseFailed failed: ObserveResponse(failed.Response, terminal: false); break;
            case ResponseUnknownEvent { Type: "response.cancelled", AdditionalProperties: { } fields }
                when fields.TryGetValue("response", out var cancelled) && cancelled.ValueKind == JsonValueKind.Object:
                var body = cancelled.Deserialize<Dictionary<string, JsonElement>>()!;
                if (body.GetValueOrDefault("metadata").ValueKind == JsonValueKind.Object)
                    body["metadata"] = JsonSerializer.SerializeToElement(Billing(body["metadata"].Deserialize<Dictionary<string, JsonElement>>(), null));
                fields["response"] = JsonSerializer.SerializeToElement(body);
                break;
        }
    }

    private static void ObserveResponse(ResponseResult result, bool terminal = true)
    {
        var metadata = result.Metadata?.ToDictionary(p => p.Key, p => JsonSerializer.SerializeToElement(p.Value));
        result.Metadata = Billing(metadata, terminal ? RequestCost(result.AdditionalProperties) : null)?.ToDictionary(p => p.Key, p => (object?)p.Value);
    }

    private sealed class Measurements
    {
        private readonly Dictionary<string, JsonElement> fields = [];
        internal decimal? Cost => RequestCost(fields);

        internal void Read(string comment)
        {
            if (comment.Length > 16 * 1024) return;
            var split = comment.IndexOf(' ');
            if (split < 0) return;
            var name = comment[..split];
            if (name is not ("energy" or "cost")) return;
            try
            {
                var block = JsonSerializer.Deserialize<JsonElement>(comment.AsSpan(name.Length));
                if (block.ValueKind == JsonValueKind.Object) fields[name] = block;
            }
            catch (JsonException) { /* Optional SSE comments do not invalidate the event stream. */ }
        }

        internal Dictionary<string, JsonElement>? Merge(Dictionary<string, JsonElement>? extensions)
        {
            foreach (var (name, value) in fields) (extensions ??= [])[name] = value;
            return extensions;
        }
    }
}
