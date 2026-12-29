using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class HopscotchLabsRegistration
{
    public static IServiceCollection AddHopscotchLabs(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, HopscotchLabsProvider.Id, "https://api.hopscotchlabs.ai/v1/");
        PublicMediaDelivery.AddClient(services, HopscotchLabsProvider.Assets);
        InferenceResponseHeaders.Register(services, HopscotchLabsProvider.Id, HopscotchLabsProvider.RequestId,
            "x-request-id", "x-hopscotch-served-by", "x-hopscotch-served-via", "x-hopscotch-provider",
            "x-hopscotch-retry-attempt-count", "x-hopscotch-cache-status", "x-hopscotch-trace-id");
        return services.AddProvider<HopscotchLabsProvider>(HopscotchLabsProvider.Id, "x-hopscotch-workflow-id");
    }
}

internal sealed partial class HopscotchLabsProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : TextRouterProvider(clients, credentials, Id)
{
    internal const string Id = "hopscotchlabs";
    internal const string Assets = Id + "-assets";
    internal const string RequestId = "x-hopscotch-request-id";

    internal override Task<Offering> ResolveAsync(string model, CancellationToken ct)
        => model.EndsWith("/translate", StringComparison.Ordinal) ? Task.FromResult(new Offering(false, false, false, Translation: true))
            : model is "unirouter/auto" or "hopscotch/auto" || model.StartsWith("profile/", StringComparison.Ordinal)
                ? Task.FromResult(new Offering(true, true, true)) : base.ResolveAsync(model, ct);

    protected override JsonElement Facts(JsonElement row) => Property(row, "uniblock");
    protected override bool IsModelAvailable(JsonElement row) => Property(row, "shutdown_date") is not { ValueKind: JsonValueKind.Number } end
        || !end.TryGetInt64(out var seconds) || seconds > DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    protected override Offering Describe(JsonElement row)
    {
        var families = Strings(Facts(row), "endpoint_families");
        return new(families.Contains("chat_completions"), families.Contains("responses"), families.Contains("messages"),
            families.Contains("completions"), families.Contains("image_generations") || families.Contains("image_edits"),
            families.Contains("audio_speech"), families.Contains("audio_transcriptions"), families.Contains("audio_translations"),
            families.Contains("decisions"));
    }

    protected override string ReadModelDescription(JsonElement row)
    {
        var facts = Facts(row);
        var details = Strings(facts, "endpoint_families").ToList();
        if (Property(facts, "capabilities") is { ValueKind: JsonValueKind.Object } capabilities)
            details.AddRange(capabilities.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String).Select(p => $"{p.Name}: {p.Value}"));
        return string.Join(", ", details);
    }

    protected override ModelPricing? Pricing(JsonElement row)
    {
        var facts = Facts(row);
        return String(facts, "currency_code") == "USD" && ReportedProviderCost.Amount(Property(facts, "input_rate_thousandths")) is { } input
            && ReportedProviderCost.Amount(Property(facts, "output_rate_thousandths")) is { } output
            ? new() { Input = input / 1_000_000_000m, Output = output / 1_000_000_000m } : null;
    }
}
