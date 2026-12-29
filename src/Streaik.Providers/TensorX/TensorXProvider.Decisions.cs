using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.TensorX;

internal sealed partial class TensorXProvider : IDecisionsProvider
{
    internal HostedSystemOneProvider DecisionAdapter { get; } = new TensorXDecisions(clients, credentials);

    public Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => DecisionAdapter.DecideAsync(request, headers, ct);

    public Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => DecisionAdapter.DecideAsync(request, headers, ct);

    protected override string? ReadModelType(JsonElement row)
        => IsDecisionMode(row) || IsDecisionMode(Property(row, "model_info")) ? "decision" : base.ReadModelType(row);

    private static bool IsDecisionMode(JsonElement row) => (String(row, "mode") ?? String(row, "type") ?? String(row, "model_type"))
        is { } mode && mode.Equals("decision", StringComparison.OrdinalIgnoreCase);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        HashSet<string>? decisions = null;
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (model.Type == "model")
            {
                if (decisions is null)
                {
                    using var client = CreateClient();
                    var result = await NativeHttp.GetAsync<JsonElement>(client, "model/info", Bearer(ApiKey()), ct);
                    decisions = Array(Property(result, "data")).Where(row => IsDecisionMode(Property(row, "model_info")))
                        .Select(row => String(row, "model_name")).OfType<string>().ToHashSet(StringComparer.Ordinal);
                }
                if (decisions.Contains(model.Id)) model.Type = "decision";
            }
            yield return model;
        }
    }

    private sealed class TensorXDecisions(IHttpClientFactory clients, IProviderCredentials credentials) : HostedSystemOneProvider(clients, credentials, Id)
    {
        protected override string ModelsPath => "models";
        protected override string ModelsField => "data";
        protected override Model? DescribeModel(JsonElement row) => null; // Discovery is handled by TensorXProvider.
        protected override string DecisionPath => "decisions";
        protected override bool SupportsImages => true;
        protected override bool ForwardDirectHeaders => true;
        protected override int QuestionLimit => 64;
        protected override int MinimumChoices => 1;
        protected override int MinimumScoreLevels => 1;
        protected override bool RequiresInstructions => false;
        protected override bool ValidQuestionId(string value) => !string.IsNullOrWhiteSpace(value);
        protected override bool AcceptsOption(JsonProperty option) => option.Name is "user" or "read_kwargs" or "stream";
        protected override bool AdditionalResponseHeader(string name) => base.AdditionalResponseHeader(name)
            || name.Equals("X-TensorX-Response-Id", StringComparison.OrdinalIgnoreCase);
        protected override string? ResponseId(JsonElement body, Dictionary<string, string?> headers)
            => headers.GetValueOrDefault("X-TensorX-Response-Id") ?? base.ResponseId(body, headers) ?? headers.GetValueOrDefault("x-request-id");

        protected override OpenAIDecisionUsage? MapOpenAIUsage(JsonElement usage, int? input, int? output)
        {
            var mapped = base.MapOpenAIUsage(usage, input, output);
            if (mapped is not null && Property(usage, "total_tokens").ValueKind != JsonValueKind.Undefined)
                mapped.TotalTokens = DecisionResults.Integer(usage, "total_tokens");
            return mapped;
        }

        protected override JsonElement BuildPayload(DecisionRequest request, JsonElement state, JsonElement images, JsonElement textState,
            Dictionary<string, object> questions)
        {
            var fields = DecisionRequests.Options(request, ProviderId).Where(option => option.Name != "images")
                .ToDictionary(option => option.Name, option => option.Value, StringComparer.Ordinal);
            if (fields.Remove("stream", out var stream) && stream.ValueKind != JsonValueKind.False)
                throw new ProviderRequestException("TensorX decisions do not support streaming.");
            NativeMediaOptions.Set(fields, "model", request.Model);
            fields["state"] = state;
            NativeMediaOptions.Set(fields, "questions", questions);
            if (images.ValueKind == JsonValueKind.Array) fields["images"] = images;
            return JsonSerializer.SerializeToElement(fields, WireJson);
        }
    }
}
