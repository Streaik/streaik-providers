using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.AI21;

public static class AI21Registration
{
    public static IServiceCollection AddAI21(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, AI21Provider.Id, "https://api.ai21.com/studio/v1/");
        return services.AddProvider<AI21Provider>(AI21Provider.Id);
    }
}

internal sealed partial class AI21Provider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "ai21";
    private const string Maestro = "maestro";
    internal static bool IsMaestro(string model) => model.Equals(Maestro, StringComparison.OrdinalIgnoreCase);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        foreach (var model in new[]
        {
            "jamba-large",
            "jamba-large-1.7",
            "jamba-large-1.7-2025-07",
            "jamba-mini",
            "jamba-mini-2",
            "jamba-mini-2-2026-01"
        })
        {
            ct.ThrowIfCancellationRequested();
            yield return new() { Id = model, Name = model, Type = "language", OwnedBy = "AI21", ContextWindow = 256000, MaxTokens = 4096, Pricing = JambaPricing(model) };
        }
        ct.ThrowIfCancellationRequested();
        yield return new() { Id = Maestro, Name = "Maestro", Type = "language", OwnedBy = "AI21", Tags = ["agent"],
            Description = "AI21's retrieval and validation agent for data-intensive tasks." };
    }

    protected override void PrepareCompatibleRequest(ChatCompletionOptions request)
    {
        base.PrepareCompatibleRequest(request);
        foreach (var message in request.Messages)
            if (message.Content.Kind == ChatMessageContentKind.Parts)
                message.Content = TextContent(message.Content.ToJsonElement());
    }

    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var result = await base.CompleteChatAsync(request, headers, ct);
        result.AdditionalProperties = ReportedProviderCost.Chat(result.AdditionalProperties, JambaCost(result.Model, request.Model, result.Usage));
        return result;
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var part in base.StreamChatAsync(request, headers, ct))
        {
            part.AdditionalProperties = ReportedProviderCost.Chat(part.AdditionalProperties, JambaCost(part.Model, request.Model, part.Usage));
            yield return part;
        }
    }

    private static decimal? JambaCost(string? model, string fallback, ChatCompletionUsage? usage)
    {
        if (usage is null || JambaPricing(model ?? fallback) is not { } pricing) return null;
        return usage.PromptTokens * pricing.Input + usage.CompletionTokens * pricing.Output;
    }

    private static ModelPricing? JambaPricing(string model) => model.ToLowerInvariant() switch
    {
        "jamba-large" or "jamba-large-1.7" or "jamba-large-1.7-2025-07" or "ai21/jamba-large" or "ai21/jamba-large-1.7"
            or "ai21/jamba-large-1.7-2025-07" => new() { Input = .000002m, Output = .000008m },
        "jamba-mini" or "jamba-mini-2" or "jamba-mini-2-2026-01" or "ai21/jamba-mini" or "ai21/jamba-mini-2"
            or "ai21/jamba-mini-2-2026-01" => new() { Input = .0000002m, Output = .0000004m },
        _ => null
    };

    private static string TextContent(JsonElement content)
        => content.ValueKind == JsonValueKind.String ? content.GetString()! : string.Join('\n', Array(content).Select(part =>
            String(part, "type") is "text" or "input_text" or "output_text" ? String(part, "text") ?? ""
                : throw new ProviderRequestException("AI21 accepts text input only.", 422)));
}
