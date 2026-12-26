using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;

namespace Streaik.Providers;

public static class FabrykaRegistration
{
    public static IServiceCollection AddFabryka(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, FabrykaProvider.Id, "https://fabryka.ai/v1/");
        return services.AddProvider<FabrykaProvider>(FabrykaProvider.Id);
    }
}

internal sealed class FabrykaProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IDecisionsProvider
{
    internal const string Id = "fabryka";
    private readonly Decisions decisions = new(clients, credentials);

    public bool UsesScopedChatOptions => true;
    protected override bool AcceptChatOptionEnvelopes => true;

    protected override string ReadModelType(JsonElement model)
        => MediaHttp.String(model, "id") is "basal-2.0-max" or "basal-omni-1.0-ultra" ? "decision" : "language";

    public Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => decisions.DecideAsync(request, headers, ct);

    public Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => decisions.DecideAsync(request, headers, ct);

    private sealed class Decisions(IHttpClientFactory clients, IProviderCredentials credentials)
        : SystemOneDecisionProvider(clients, credentials, Id)
    {
        protected override bool DirectResult => true;
        protected override string DecisionPath => "systemone";
        protected override int QuestionLimit => int.MaxValue;

        // Model discovery is dynamic; let System One validate the requested model.
        protected override Task ValidateModelAsync(string model, CancellationToken ct) => Task.CompletedTask;

        protected override (JsonElement State, JsonElement Images, JsonElement TextState) MapState(DecisionRequest request)
        {
            if (DecisionRequests.Options(request, Id).Any())
                throw new ProviderRequestException("Fabryka System One does not support additional decision options.");
            var state = DecisionRequests.State(request);
            return (state, default, state);
        }

        protected override JsonElement BuildPayload(string model, JsonElement state, JsonElement images, JsonElement textState, Dictionary<string, object> questions)
            => JsonSerializer.SerializeToElement(new { model, state, questions }, WireJson);
    }
}
