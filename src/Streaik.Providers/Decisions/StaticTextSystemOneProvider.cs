using System.Text.Json;
using static Streaik.Providers.Decisions.DecisionResults;

namespace Streaik.Providers.Decisions;

// The public model is a routing alias. Keep the upstream's resolved name in native metadata.
internal abstract class StaticTextSystemOneProvider(IHttpClientFactory clients, IProviderCredentials credentials, string id)
    : DirectSystemOneProvider(clients, credentials, id)
{
    protected abstract string ResolvedName(string model);

    protected override Task ValidateModelAsync(string model, CancellationToken ct)
    {
        _ = ResolvedName(model);
        return Task.CompletedTask;
    }

    protected override string ResolveResponseModel(JsonElement result, string requestedModel)
    {
        var served = RequiredModel(result);
        if (served != requestedModel && served != ResolvedName(requestedModel))
            throw new JsonException("Unexpected System One response model.");
        return requestedModel;
    }

    protected override string? ResponseId(JsonElement body, Dictionary<string, string?> headers)
        => String(body, "request_id") ?? headers.GetValueOrDefault("X-Request-ID") ?? base.ResponseId(body, headers);

    // The wrapped Decision API's question and payload limits do not apply here.
    protected override int QuestionLimit => int.MaxValue;
    protected override int ChoiceLimit(string model) => int.MaxValue;
    protected override int MaximumScoreLevels => int.MaxValue;
    protected override bool ValidQuestionId(string value) => !string.IsNullOrWhiteSpace(value);

    protected override JsonElement BuildPayload(string model, JsonElement state, JsonElement images, JsonElement textState,
        Dictionary<string, object> questions)
    {
        if (state.ValueKind is not (JsonValueKind.String or JsonValueKind.Object or JsonValueKind.Array))
            throw new ProviderRequestException("Expected text, object or array decision state.");
        return JsonSerializer.SerializeToElement(new { model, state, questions }, WireJson);
    }
}
