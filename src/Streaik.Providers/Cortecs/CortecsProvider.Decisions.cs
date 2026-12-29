using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class CortecsProvider : IDecisionsProvider
{
    private readonly CortecsDecisions _decisions = new(clients, credentials);

    public Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _decisions.DecideAsync(request, headers, ct);

    public async Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.AdditionalProperties?.ContainsKey("assets") == true || request.Input?.Items?.OfType<OpenAIDecisionInputMessage>()
            .Any(message => message.Content.Parts?.Any(part => part is OpenAIDecisionInputImage) == true) == true)
            return await _decisions.DecideAsync(request, headers, ct);

        using var client = CreateClient();
        var key = ApiKey();
        JsonElement safe = default;
        var normalized = await OpenAICompatibleDecisions.DecideNativeAsync(client, "decisions", key, request, headers, ct, normalize: raw =>
        {
            safe = NativeMediaOptions.SafeResult(raw, key);
            var usage = Property(safe, "usage");
            if (Property(usage, "total_tokens").ValueKind != JsonValueKind.Undefined) return safe;
            var (input, output) = DecisionResults.Usage(safe);
            var fields = ToObject(safe);
            fields["usage"]!["total_tokens"] = checked(input + output);
            return JsonSerializer.SerializeToElement(fields, Json);
        });
        var result = normalized.Deserialize<OpenAIDecisionResponse>(DecisionRequests.Json)!;
        (result.AdditionalProperties ??= [])["providerMetadata"] = JsonSerializer.SerializeToElement(NativeMediaOptions.Metadata(Id, safe), Json);
        return result;
    }

    private sealed class CortecsDecisions(IHttpClientFactory clients, IProviderCredentials credentials) : HostedSystemOneProvider(clients, credentials, Id)
    {
        protected override string ModelsPath => "models";
        protected override string ModelsField => "data";
        protected override Model? DescribeModel(JsonElement row) => null; // Discovery is handled by CortecsProvider.
        protected override string DecisionPath => "systemone";
        protected override bool SupportsImages => true;
        protected override bool ForwardDirectHeaders => true;
        protected override int QuestionLimit => 128;
        protected override int MinimumChoices => 1;
        protected override int MinimumScoreLevels => 1;
        protected override bool RequiresInstructions => false;
        protected override bool ValidQuestionId(string value) => !string.IsNullOrWhiteSpace(value);
        protected override string ResolveResponseModel(JsonElement result, string requestedModel) => String(result, "model") ?? requestedModel;
        protected override bool AdditionalResponseHeader(string name) => base.AdditionalResponseHeader(name)
            || name.ToLowerInvariant() is "x-cortecs-model" or "x-cortecs-provider";

        protected override bool AcceptsOption(JsonProperty option) => option.Name is "assets" or "preference" or "allowed_providers"
            or "eu_native" or "provider_order" or "quantizations" or "allow_zero_data_retention" or "require_model_presets"
            or "enable_model_fallback" or "fallbacks";

        protected override JsonElement BuildPayload(DecisionRequest request, JsonElement state, JsonElement images, JsonElement textState,
            Dictionary<string, object> questions)
        {
            var fields = DecisionRequests.Options(request, ProviderId).Where(option => option.Name != "images")
                .ToDictionary(option => option.Name, option => option.Value, StringComparer.Ordinal);
            if (images.ValueKind == JsonValueKind.Array && images.GetArrayLength() > 0)
            {
                var existing = fields.GetValueOrDefault("assets");
                var assets = existing.ValueKind switch
                {
                    JsonValueKind.Null or JsonValueKind.Undefined => new System.Text.Json.Nodes.JsonObject(),
                    JsonValueKind.Object => ToObject(existing),
                    _ => throw new ProviderRequestException("Cortecs decision assets must be an object.")
                };
                var references = new List<string>();
                var index = 0;
                foreach (var image in images.EnumerateArray())
                {
                    var url = image.ValueKind == JsonValueKind.String ? image.GetString() : null;
                    if (url is null || !DecisionRequests.IsInlineImage(url))
                        throw new ProviderRequestException("Cortecs decision assets require inline base64 images.");
                    var comma = url.IndexOf(',');
                    var format = url[11..(comma - 7)].ToLowerInvariant();
                    string name;
                    do { name = $"image-{++index}.{format}"; } while (assets.ContainsKey(name));
                    assets[name] = new System.Text.Json.Nodes.JsonObject { ["type"] = "image", ["format"] = format, ["data_base64"] = url[(comma + 1)..] };
                    references.Add($"image:{name}");
                }
                fields["assets"] = JsonSerializer.SerializeToElement(assets, WireJson);
                var marker = string.Join(" ", references);
                state = state.ValueKind == JsonValueKind.String ? JsonSerializer.SerializeToElement($"{state.GetString()} {marker}".TrimStart(), WireJson)
                    : JsonSerializer.SerializeToElement<object[]>([state, marker], WireJson);
            }
            NativeMediaOptions.Set(fields, "model", request.Model);
            fields["state"] = state;
            NativeMediaOptions.Set(fields, "questions", questions);
            return JsonSerializer.SerializeToElement(fields, WireJson);
        }
    }
}
