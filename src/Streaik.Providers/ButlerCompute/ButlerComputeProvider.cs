using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class ButlerComputeRegistration
{
    public static IServiceCollection AddButlerCompute(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ButlerComputeProvider.Id, "https://api.butlercompute.com/v1/");
        return services.AddProvider<ButlerComputeProvider>(ButlerComputeProvider.Id, "anthropic-version");
    }
}

internal sealed class ButlerComputeProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleTextProvider(clients, credentials, Id, "messages", nativeOptionEnvelopes: true,
        errorCode: body => String(Property(body, "error"), "code")), IDecisionsProvider
{
    internal const string Id = "butlercompute";
    private readonly ButlerDecisions systemOne = new(clients, credentials);
    protected override bool AcceptChatOptionEnvelopes => true;

    public override IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct)
        => StaticModelListing.IntersectAsync(Id, base.ListModelsAsync(ct), ct);

    public async Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        return await OpenAICompatibleDecisions.DecideAsync(client, "decisions", ApiKey(), request, headers, ct);
    }

    public Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => systemOne.DecideAsync(request, headers, ct);

    private sealed class ButlerDecisions(IHttpClientFactory clients, IProviderCredentials credentials)
        : SystemOneDecisionProvider(clients, credentials, Id)
    {
        protected override bool DirectResult => true;
        protected override string DecisionPath => "systemone";
        // The default limits and model allowlist belong to Decision API, not Butler.
        protected override int QuestionLimit => int.MaxValue;
        protected override Task ValidateModelAsync(string model, CancellationToken ct) => Task.CompletedTask;

        protected override (JsonElement State, JsonElement Images, JsonElement TextState) MapState(DecisionRequest request)
        {
            var state = DecisionRequests.State(request);
            return (state, default, state);
        }

        protected override JsonElement BuildPayload(DecisionRequest request, JsonElement state, JsonElement images,
            JsonElement textState, Dictionary<string, object> questions)
        {
            var body = DecisionRequests.Options(request, Id).ToDictionary(p => p.Name, p => p.Value, StringComparer.OrdinalIgnoreCase);
            NativeMediaOptions.Set(body, "model", request.Model);
            body["state"] = state;
            NativeMediaOptions.Set(body, "questions", questions);
            return JsonSerializer.SerializeToElement(body, Json);
        }
    }
}
