using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.Decisions.DecisionRequests;
using static Streaik.Providers.Decisions.DecisionResults;

namespace Streaik.Providers;

public static class EevoRegistration
{
    public static IServiceCollection AddEevo(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, EevoProvider.Id, "https://eevo.io/api/");
        return services.AddProvider<EevoProvider>(EevoProvider.Id);
    }
}

internal sealed class EevoProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : DirectSystemOneProvider(clients, credentials, Id)
{
    internal const string Id = "eevo";
    protected override bool RequiresInstructions => false;
    protected override bool SupportsImages => true;
    protected override bool SupportsBox => true;
    protected override int QuestionLimit => int.MaxValue;
    protected override int ChoiceLimit(string model) => int.MaxValue;
    protected override int MinimumChoices => 1;
    protected override int MinimumScoreLevels => 1;
    protected override int MaximumScoreLevels => 64;
    protected override bool ValidQuestionId(string value) => !string.IsNullOrWhiteSpace(value);
    protected override bool AcceptsOption(JsonProperty option) => option switch
    {
        { Name: "metadata" or "assets", Value.ValueKind: JsonValueKind.Object } => true,
        { Name: "share_with_org", Value.ValueKind: JsonValueKind.True or JsonValueKind.False } => true,
        _ => false
    };

    protected override Task ValidateModelAsync(string model, CancellationToken ct)
        => model.StartsWith("eevo-", StringComparison.Ordinal) ? base.ValidateModelAsync(model, ct)
            : throw new ProviderRequestException("Unknown Eevo model.", 404);

    protected override JsonElement BuildPayload(DecisionRequest request, JsonElement state, JsonElement images,
        JsonElement textState, Dictionary<string, object> questions)
    {
        var fields = new Dictionary<string, object> { ["model"] = request.Model, ["questions"] = questions };
        var assets = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var option in Options(request, Id))
        {
            if (option.Name == "assets")
                foreach (var asset in option.Value.EnumerateObject())
                {
                    var format = String(asset.Value, "format");
                    var data = String(asset.Value, "data_base64");
                    if (format is not ("png" or "jpeg" or "jpg") || data is not { Length: > 0 and <= 22369624 }
                        || !IsInlineImage($"data:image/{format};base64,{data}") || !assets.TryAdd(asset.Name, asset.Value))
                        throw new ProviderRequestException("Expected uniquely named inline PNG or JPEG assets.");
                }
            else if (option.Name != "images") fields.Add(option.Name, option.Value);
        }
        if (images.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var image in images.EnumerateArray())
            {
                var url = image.ValueKind == JsonValueKind.String ? image.GetString() : null;
                if (url is null || !IsInlineImage(url)) throw new ProviderRequestException("Expected inline Eevo image.");
                var comma = url.IndexOf(',');
                var format = url[..comma].ToLowerInvariant() switch
                {
                    "data:image/png;base64" => "png",
                    "data:image/jpeg;base64" or "data:image/jpg;base64" => "jpeg",
                    _ => throw new ProviderRequestException("Eevo supports PNG and JPEG assets only.")
                };
                if (url.Length - comma - 1 > 22369624) throw new ProviderRequestException("Eevo image is too large.", 413);
                string name;
                do { name = $"image{Index(++index)}"; } while (assets.ContainsKey(name));
                assets.Add(name, JsonSerializer.SerializeToElement(new { type = "image", format, data_base64 = url[(comma + 1)..] }));
            }
        }
        if (assets.Count > 0) fields["assets"] = assets;
        if (state.ValueKind == JsonValueKind.String && state.GetString() == "" && assets.Count > 0)
            state = JsonSerializer.SerializeToElement(Array.Empty<string>());
        if (state.ValueKind is not (JsonValueKind.String or JsonValueKind.Object or JsonValueKind.Array)
            || state.ValueKind == JsonValueKind.String && state.GetString() == "")
            throw new ProviderRequestException("Eevo requires text, object or array state.");
        fields["state"] = state;
        foreach (var question in request.Questions.Values)
        {
            if (question.Instructions is { } instruction && instruction.Value.ValueKind != JsonValueKind.String
                || question is DecisionScoreQuestion score && score.Criteria.Any(x => x?.Value.ValueKind != JsonValueKind.String)
                || question is DecisionChoiceQuestion choice && choice.Criteria.Values.Any(x => x is not null && x.Value.ValueKind != JsonValueKind.String))
                throw new ProviderRequestException("Eevo instructions, score levels and choice descriptions must be text.");
            if (question is DecisionBoxQuestion && (assets.Count == 0 || string.IsNullOrWhiteSpace(question.Instructions?.Value.GetString())))
                throw new ProviderRequestException("Eevo box questions require an image and instructions.");
        }
        return JsonSerializer.SerializeToElement(fields, WireJson);
    }

    protected override DecisionAnswer ReadAnswer(DecisionQuestion question, JsonElement answer)
    {
        if (question is not DecisionBoxQuestion) return base.ReadAnswer(question, answer);
        if (String(answer, "type") != "box") throw new JsonException("Expected Eevo box answer.");
        var found = Probability(Property(answer, "found"));
        var box = Property(answer, "box");
        // A missing object has no coordinates. Keep the native found probability in metadata.
        if (box.ValueKind == JsonValueKind.Null && found < 0.5) return new DecisionRefusalAnswer();
        var edges = new DecisionBox { Top = Probability(Property(box, "top")), Bottom = Probability(Property(box, "bottom")),
            Left = Probability(Property(box, "left")), Right = Probability(Property(box, "right")) };
        if (found < 0.5 || edges.Top > edges.Bottom || edges.Left > edges.Right) throw new JsonException("Invalid Eevo box.");
        return new DecisionBoxAnswer { Box = edges };
    }

    protected override Task<(JsonElement Body, Dictionary<string, string?> Headers)> PostDecisionAsync(HttpClient client,
        JsonElement payload, string key, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => NativeHttp.PostJsonAsync(client, DecisionPath, payload, NativeHttp.Bearer(key), headers, WireJson, ct,
            errorCode: body => String(Property(body, "error"), "type"));

    protected override Task<decimal?> DecisionCostAsync(HttpClient client, string model, JsonElement usage, CancellationToken ct)
        // Input is already billable usage across all orderings. Output is free.
        => Task.FromResult<decimal?>(Property(usage, "input_tokens").ValueKind == JsonValueKind.Number
            ? Integer(usage, "input_tokens") * 0.042m / 1_000_000m : null);
}
