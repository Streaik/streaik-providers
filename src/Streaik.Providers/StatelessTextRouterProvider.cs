using System.Text.Json;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

// Every listed chat model serves all three protocols. Inference never needs a catalog or billing lookup.
internal abstract class StatelessTextRouterProvider(IHttpClientFactory clients, IProviderCredentials credentials, string id)
    : TextRouterProvider(clients, credentials, id)
{
    private static readonly Offering All = new(Chat: true, Responses: true, Messages: true);
    protected override bool HasPublicCatalog => true;
    protected override Offering Describe(JsonElement row) => All;
    internal override Task<Offering> ResolveAsync(string model, CancellationToken ct) => Task.FromResult(All);

    internal static void PrepareResponse(Dictionary<string, JsonElement> body)
    {
        if (body.GetValueOrDefault("store").ValueKind == JsonValueKind.True ||
            body.GetValueOrDefault("background").ValueKind == JsonValueKind.True ||
            new[] { "previous_response_id", "conversation", "prompt", "context_management" }.Any(key =>
                body.GetValueOrDefault(key).ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)) ||
            Array(body.GetValueOrDefault("input")).Any(item => String(item, "type") == "item_reference"))
            throw new ProviderRequestException("This Responses endpoint is stateless. Send the full input.", 422);

        // VIA stores for 30 days when omitted. Set this after merging provider options.
        NativeMediaOptions.Set(body, "store", false);
    }

    protected static decimal? HeaderCost(HttpResponseMessage response, string name)
        => response.Headers.TryGetValues(name, out var values) && values.ToArray() is [var value]
            ? ReportedProviderCost.Amount(JsonSerializer.SerializeToElement(value)) : null;

    protected abstract override Task<Receipt> TextReceiptAsync(HttpResponseMessage response, JsonElement raw, string path,
        bool stream, JsonElement counts, CancellationToken ct);
}
