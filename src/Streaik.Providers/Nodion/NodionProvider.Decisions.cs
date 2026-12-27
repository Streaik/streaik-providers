using System.Text;
using System.Text.Json;
using Streaik.OpenAI.Models;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Nodion;

internal sealed partial class NodionProvider
{
    internal HostedSystemOneProvider DecisionAdapter => decisions;

    public Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => decisions.DecideAsync(request, headers, ct);

    public Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => decisions.DecideAsync(request, headers, ct);

    private sealed class NodionDecisions(IHttpClientFactory clients, IProviderCredentials credentials)
        : HostedSystemOneProvider(clients, credentials, Id)
    {
        protected override string ModelsPath => "models";
        protected override string ModelsField => "data";
        protected override Model? DescribeModel(JsonElement row) => String(row, "id") is { Length: > 0 }
            && (Kind(row) == "decision" || Property(row, "supports_decisions").ValueKind == JsonValueKind.True)
            ? Describe(row, Kind(row), "decision") : null;

        protected override string DecisionPath => "systemone";
        protected override int QuestionLimit => 16;
        protected override int MinimumChoices => 1;
        protected override int ChoiceLimit(string model) => 26;
        protected override int ChoiceNameLimit => 256;
        protected override bool RequiresInstructions => false;
        protected override bool ValidQuestionId(string value) => !string.IsNullOrWhiteSpace(value) && value.EnumerateRunes().Count() <= 128;
        protected override bool ForwardDirectHeaders => true;

        protected override string? ResponseId(JsonElement body, Dictionary<string, string?> headers)
            => headers.GetValueOrDefault("X-Request-ID");

        protected override JsonElement BuildPayload(string model, JsonElement state, JsonElement images, JsonElement textState,
            Dictionary<string, object> questions)
        {
            var payload = JsonSerializer.SerializeToElement(new { model, state, questions }, WireJson);
            if (Encoding.UTF8.GetByteCount(payload.GetRawText()) > 512 * 1024)
                throw new ProviderRequestException("Nodion System One requests are limited to 512 KiB.", 422);
            return payload;
        }

        protected override Task<(JsonElement Body, Dictionary<string, string?> Headers)> PostDecisionAsync(HttpClient client, JsonElement payload,
            string key, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
            => NativeHttp.PostJsonAsync(client, DecisionPath, payload, NativeHttp.Bearer(key), headers, WireJson, ct, errorText: ErrorDetail);

        private static string? ErrorDetail(JsonElement body) => Property(body, "detail") switch
        {
            { ValueKind: JsonValueKind.String } detail => detail.GetString(),
            { ValueKind: JsonValueKind.Array } fields => string.Join("; ", fields.EnumerateArray().Select(field =>
                $"{string.Join('.', Array(Property(field, "loc")).Select(part => part.ToString()))}: {String(field, "msg")}")),
            _ => null
        };
    }
}
