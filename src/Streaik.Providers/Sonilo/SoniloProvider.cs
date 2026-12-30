using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public interface ISoniloOperations
{
    Task<JsonElement> CountTokensAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct);
}

public static class SoniloRegistration
{
    public static IServiceCollection AddSonilo(this IServiceCollection services)
    {
        // A replay of an inference POST is a second purchase. No retry or redirect handler.
        ProviderServiceCollectionExtensions.AddClient(services, SoniloProvider.Id, (_, client) =>
        {
            client.BaseAddress = new("https://api.sonilo.com/v1/");
            client.Timeout = TimeSpan.FromMinutes(16);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Streaik/1.0");
        });
        PublicMediaDelivery.AddClient(services, SoniloProvider.Assets);
        services.AddScoped<ISoniloOperations>(sp => sp.GetRequiredService<SoniloProvider>());
        return services.AddProvider<SoniloProvider>(SoniloProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class SoniloProvider(IHttpClientFactory clients, IProviderCredentials credentials, TimeProvider? clock = null)
    : TextRouterProvider(clients, credentials, Id), ISoniloOperations, IImageModelRoutingProvider, IVideoProvider, ISpeechProvider, IChatAudioRoutingProvider
{
    internal const string Id = "sonilo", Assets = "sonilo-assets";
    private const string Video = "seedance-2.5-flash", Music = "text-to-music";
    private static readonly Dictionary<string, Offering> Media = StaticModelListing.Read(Id, default).ToDictionary(
        model => model.Id, model => new Offering(false, false, false, Image: model.Type == "image",
            Video: model.Type == "video", Speech: model.Type == "speech"));

    protected override bool RequestStreamUsage => true;
    protected override Offering Describe(JsonElement row)
    {
        var paths = Strings(row, "endpoints");
        return new(paths.Contains("/v1/chat/completions"), paths.Contains("/v1/responses"), paths.Contains("/v1/messages"));
    }

    internal override Task<Offering> ResolveAsync(string model, CancellationToken ct)
        => Media.TryGetValue(model, out var item) ? Task.FromResult(item) : base.ResolveAsync(model, ct);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        await foreach (var model in base.ListModelsAsync(ct)) yield return model;
        foreach (var model in StaticModelListing.Read(Id, ct)) yield return model;
    }

    protected override ModelPricing? Pricing(JsonElement model)
    {
        var price = Property(model, "pricing");
        if (String(price, "currency") != "USD" || String(price, "unit") != "1M tokens"
            || ProviderPrices.ReadPair(price, "input", "output") is not { } pair) return null;
        pair.Input /= 1_000_000m;
        pair.Output /= 1_000_000m;
        if (ProviderPrices.TokenPrice(Property(price, "cached_input")) is >= 0 and var cached) pair.InputCacheRead = cached / 1_000_000m;
        return pair;
    }

    protected override Task<Receipt> TextReceiptAsync(HttpResponseMessage response, JsonElement raw, string path,
        bool stream, JsonElement counts, CancellationToken ct) => Task.FromResult(new Receipt(null, default, new()));

    protected override void ValidateEnvelope(JsonElement raw)
    {
        var error = Property(raw, "error");
        if (error.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined && String(raw, "type") != "error") return;
        var code = ErrorCode(raw) ?? String(raw, "code");
        var message = String(error, "message") ?? String(raw, "message") ?? String(raw, "error") ?? "Sonilo request failed.";
        var status = code switch
        {
            "payment_required" or "insufficient_balance" => HttpStatusCode.PaymentRequired,
            "rate_limit_exceeded" => HttpStatusCode.TooManyRequests,
            "invalid_request" => HttpStatusCode.BadRequest,
            _ => HttpStatusCode.BadGateway
        };
        throw new UpstreamHttpException(status, ProviderErrorText.Sanitize(message, [ApiKey()]) ?? "Sonilo request failed.")
        { NativeCode = status == HttpStatusCode.PaymentRequired ? "insufficient_balance" : code is { Length: <= 100 } &&
            code.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') && !code.Contains(ApiKey(), StringComparison.Ordinal) ? code : null };
    }

    public async Task<JsonElement> CountTokensAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = NativeOptionsPayload.Build(request, Id, MessagesJson.Default, mediaOptions: true, legacyMetadata: true);
        body.Remove("stream");
        using var client = CreateClient();
        var (raw, _) = await NativeHttp.PostJsonAsync(client, "messages/count_tokens", body, ChatAuth(), headers, MessagesJson.Default, ct, errorCode: ErrorCode);
        ValidateEnvelope(raw);
        return raw;
    }
}
