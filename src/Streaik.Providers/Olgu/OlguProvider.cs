using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class OlguRegistration
{
    public static IServiceCollection AddOlgu(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, OlguProvider.Id, "https://olgu.ai/api/v1/");
        return services.AddProvider<OlguProvider>(OlguProvider.Id);
    }
}

internal sealed class OlguProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "olgu";
    bool INativeChatOptionsProvider.UsesScopedChatOptions => true;
    protected override string ReadModelType(JsonElement model) => "language";
    protected override int? ReadContextWindow(JsonElement model)
        => base.ReadContextWindow(model) ?? (String(model, "id") == "olgu-8b" ? 32768 : null);
    protected override int? ReadMaxTokens(JsonElement model)
        => base.ReadMaxTokens(model) ?? (String(model, "id") == "olgu-8b" ? 32768 : null);

    private static readonly HashSet<string> ScopedOptions = ["response_format", "seed", "presence_penalty", "frequency_penalty", "stop"];

    protected override object BuildCompatiblePayload(ChatCompletionOptions request, bool stream)
    {
        if (stream) (request.StreamOptions ??= new()).IncludeUsage ??= true;
        var body = NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true, scopedOverrides: ScopedOptions);
        // Unlike standard chat options, web_search belongs inside the native olgu object.
        if (body.Remove("web_search", out var search))
        {
            if (search.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new ProviderRequestException("olgu.web_search must be a boolean.");
            if (search.GetBoolean())
            {
                if (request.Tools?.Any() == true || body.ContainsKey("response_format"))
                    throw new ProviderRequestException("Olgu web search cannot be combined with tools or response_format.");
                body.Remove("tools"); // The chat DTO serializes absent tools as an empty list.
            }
            body[Id] = JsonSerializer.SerializeToElement(new { web_search = search });
        }
        return body;
    }

    // Keep TRY separate from the gateway's currency-less price. Never infer a charge from the balance or sources.
    internal static JsonElement UsageForTelemetry(object? usage, JsonElement native)
    {
        var measured = usage is null ? new System.Text.Json.Nodes.JsonObject() : ToObject(usage);
        if (ReportedProviderCost.Amount(Property(native, "cost_try")) is { } amount)
            measured["cost_try"] = amount;
        return JsonSerializer.SerializeToElement(measured);
    }
}
