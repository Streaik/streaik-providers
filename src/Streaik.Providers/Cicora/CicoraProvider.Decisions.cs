using System.Text.Json;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class CicoraProvider
{
    private const string ImagesHeader = "typesafe-danger-zone-images", LongHeader = "typesafe-danger-zone-long-context";
    private readonly Jev decisions = new(clients, credentials, false), systemOne = new(clients, credentials, true);

    internal DirectSystemOneProvider DecisionAdapter(IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers)
    {
        foreach (var header in headers.Where(p => p.Key.ToLowerInvariant() is ImagesHeader or LongHeader))
            if (header.Value != "true") throw new ProviderRequestException("TypeSafe opt-in headers must be true or omitted.");
        return options?.GetValueOrDefault("systemone").ValueKind == JsonValueKind.True || headers.Keys.Any(k => k.ToLowerInvariant() is ImagesHeader or LongHeader)
            ? systemOne : decisions;
    }
    public Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => DecisionAdapter(DecisionRequests.Options(request, Id).ToDictionary(p => p.Name, p => p.Value), headers).DecideAsync(request, headers, ct);
    public Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => DecisionAdapter(request.AdditionalProperties, headers).DecideAsync(request, headers, ct);

    private sealed class Jev(IHttpClientFactory factory, IProviderCredentials keys, bool system) : CompatibleSystemOne(factory, keys, Id)
    {
        protected override string DecisionPath => system ? "systemone" : "/api/alpha/decisions";
        protected override bool RequiresInstructions => !system;
        protected override bool SupportsImages => system;
        protected override bool SupportsBox => system;
        protected override int MinimumChoices => 1;
        protected override int MinimumScoreLevels => 1;
        protected override bool AcceptsOption(JsonProperty option) => option.Name == "systemone" || system && option.Name == "assets";
        protected override JsonElement BuildPayload(DecisionRequest request, JsonElement state, JsonElement images, JsonElement textState,
            Dictionary<string, object> questions)
        {
            var assets = new Dictionary<string, JsonElement>();
            foreach (var option in DecisionRequests.Options(request, Id).Where(p => p.Name == "assets"))
            {
                if (option.Value.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("Expected named System One assets.");
                foreach (var asset in option.Value.EnumerateObject()) assets.Add(asset.Name, asset.Value);
            }
            foreach (var image in MediaHttp.Array(images))
            {
                var data = image.ValueKind == JsonValueKind.String ? image.GetString() : null;
                var format = data?.Split(',')[0] switch { "data:image/png;base64" => "png", "data:image/jpeg;base64" => "jpeg",
                    _ => throw new ProviderRequestException("System One requires inline PNG or JPEG.") };
                var name = $"image_{assets.Count}";
                if (!assets.TryAdd(name, JsonSerializer.SerializeToElement(new { type = "image", format, data_base64 = data![(data.IndexOf(',') + 1)..] })))
                    throw new ProviderRequestException("Duplicate System One asset name.");
            }
            return assets.Count == 0 ? base.BuildPayload(request, state, images, textState, questions)
                : JsonSerializer.SerializeToElement(new { model = request.Model, state, questions, assets }, WireJson);
        }
        protected override Task<(JsonElement Body, Dictionary<string, string?> Headers)> PostDecisionAsync(HttpClient client,
            JsonElement payload, string key, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        {
            if ((payload.TryGetProperty("assets", out _) || payload.GetProperty("questions").EnumerateObject().Any(q => MediaHttp.String(q.Value, "type") == "box"))
                && !headers.Keys.Any(h => h.Equals(ImagesHeader, StringComparison.OrdinalIgnoreCase)))
                throw new ProviderRequestException("Image and Box requests require explicit System One image opt-in.");
            return base.PostDecisionAsync(client, payload, key, headers, ct);
        }
    }
}
