using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class NeuralwattRegistration
{
    public static IServiceCollection AddNeuralwatt(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, NeuralwattProvider.Id, "https://api.neuralwatt.com/v1/");
        return services.AddProvider<NeuralwattProvider>(NeuralwattProvider.Id);
    }
}

internal sealed class NeuralwattProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "neuralwatt";
    public bool UsesScopedChatOptions => true;
    protected override bool AcceptChatOptionEnvelopes => true;

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        PrepareCompatibleRequest(request);
        using var message = NativeHttp.Post(ChatEndpointFor(request.Model), BuildCompatiblePayload(request, true), ChatAuth(), headers, Json, "text/event-stream");
        using var response = await NativeHttp.SendAsync(client, message, ct);

        // The billable total is a separate SSE comment, normally following the native usage frame.
        decimal? cost = null;
        ChatCompletionUpdate? pending = null;
        var terminal = false;
        await foreach (var frame in NativeHttp.ReadSseFramesAsync(response, ct, observeComment: comment => cost = ReadCost(comment) ?? cost))
        {
            if (frame.Data == "[DONE]") { terminal = true; break; }
            var part = JsonSerializer.Deserialize<ChatCompletionUpdate>(frame.Data, Json) ?? throw new JsonException("Missing Neuralwatt chat event.");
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
            pending.AdditionalProperties = ReportedProviderCost.Chat(pending.AdditionalProperties, cost);
            yield return pending;
        }
    }

    private static decimal? ReadCost(string comment)
    {
        const string prefix = "cost";
        if (!comment.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || comment.Length > 16 * 1024) return null;
        try
        {
            using var json = JsonDocument.Parse(comment[prefix.Length..]);
            return ReportedProviderCost.Amount(Property(json.RootElement, "request_cost_usd"));
        }
        catch (JsonException) { return null; }
    }
}
