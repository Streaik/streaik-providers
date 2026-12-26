using System.Text;
using System.Text.Json;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;

namespace Streaik.Providers;

internal sealed partial class InferwayProvider : IDecisionsProvider
{
    public Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => decisions.DecideAsync(request, headers, ct);

    public Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => decisions.DecideAsync(request, headers, ct);

    private sealed class Decisions(IHttpClientFactory factory, IProviderCredentials keys, Func<string, CancellationToken, Task<string?>> resolve)
        : SystemOneDecisionProvider(factory, keys, Id)
    {
        protected override bool DirectResult => true;
        protected override string DecisionPath => "systemone";
        protected override int QuestionLimit => 64;
        protected override int MinimumChoices => 1;
        protected override bool UsesTextNoulCriteria(string model) => true;

        protected override async Task ValidateModelAsync(string model, CancellationToken ct)
        {
            if (await resolve(model, ct) != "decision") throw new ProviderRequestException("Unknown Inferway Decisions model.", 404);
        }

        protected override JsonElement MapOpenAIState(JsonElement input) => TextOnly(input);

        protected override (JsonElement State, JsonElement Images, JsonElement TextState) MapState(DecisionRequest request)
        {
            if (DecisionRequests.Options(request, Id).Any()) throw new ProviderRequestException("Unsupported Inferway Decisions options.", 422);
            var state = TextOnly(DecisionRequests.State(request, allowImages: false));
            return (state, default, state);
        }

        protected override JsonElement BuildPayload(string model, JsonElement state, JsonElement images, JsonElement textState, Dictionary<string, object> questions)
        {
            var payload = JsonSerializer.SerializeToElement(new { model, state, questions }, MediaHttp.Json);
            if (Encoding.UTF8.GetByteCount(payload.GetRawText()) > 32 * 1024 * 1024)
                throw new ProviderRequestException("Inferway Decisions requests are limited to 32 MiB.", 413);
            return payload;
        }

        private static JsonElement TextOnly(JsonElement input)
        {
            if (input.ValueKind == JsonValueKind.Object)
            {
                if (MediaHttp.String(input, "type") is "input_image" or "image" or "input_file" or "file"
                    || input.TryGetProperty("assets", out _))
                    throw new ProviderRequestException("Inferway Decisions currently accepts text and structured state without image assets.", 422);
                foreach (var field in input.EnumerateObject()) TextOnly(field.Value);
            }
            else if (input.ValueKind == JsonValueKind.Array)
                foreach (var item in input.EnumerateArray()) TextOnly(item);
            return input;
        }
    }
}
