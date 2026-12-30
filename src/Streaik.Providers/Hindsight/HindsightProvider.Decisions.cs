using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class HindsightProvider
{
    protected override bool SupportsImages => true;
    protected override int QuestionLimit => int.MaxValue;
    protected override int ChoiceLimit(string model) => int.MaxValue;
    protected override int MinimumChoices => 1;
    protected override bool ValidQuestionId(string value) => !string.IsNullOrWhiteSpace(value);
    protected override Task ValidateModelAsync(string model, CancellationToken ct) => Task.CompletedTask;
    protected override bool AcceptsOption(JsonProperty option) => option.Name is not ("model" or "state" or "questions");

    protected override JsonElement BuildPayload(DecisionRequest request, JsonElement state, JsonElement images,
        JsonElement textState, Dictionary<string, object> questions)
    {
        var fields = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "model", "state", "questions", "images" });
        Dictionary<string, JsonElement> assets = new(StringComparer.Ordinal);
        if (fields.Remove("assets", out var named))
        {
            if (named.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("Hindsight assets must be a named object.");
            foreach (var item in named.EnumerateObject())
            {
                if (String(item.Value, "type") != "image" || String(item.Value, "format") is not ("png" or "jpeg" or "jpg")
                    || !Base64(String(item.Value, "data_base64")) || item.Value.TryGetProperty("url", out _))
                    throw new ProviderRequestException("Hindsight decision assets must be inline images.", 422);
                assets.Add(item.Name, item.Value);
            }
        }
        var text = state.ValueKind == JsonValueKind.String ? state.GetString()! : state.GetRawText();
        var number = 0;
        foreach (var image in Array(images))
        {
            if (image.ValueKind != JsonValueKind.String || image.GetString() is not { } uri || !InlineImage(uri))
                throw new ProviderRequestException("Hindsight decision images must be inline PNG or JPEG.", 422);
            string name;
            do { name = $"image{++number}"; } while (assets.ContainsKey(name));
            var format = uri["data:image/".Length..uri.IndexOf(';')];
            assets[name] = JsonSerializer.SerializeToElement(new { type = "image", format, data_base64 = uri[(uri.IndexOf(',') + 1)..] });
            text += $"\n{name}";
        }
        if (assets.Count > 0) NativeMediaOptions.Set(fields, "assets", assets);
        NativeMediaOptions.Set(fields, "model", request.Model);
        NativeMediaOptions.Set(fields, "state", text);
        fields["questions"] = JsonSerializer.SerializeToElement(questions, WireJson);
        return JsonSerializer.SerializeToElement(fields, WireJson);
    }

    protected override Task<(JsonElement Body, Dictionary<string, string?> Headers)> PostDecisionAsync(HttpClient client,
        JsonElement payload, string key, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => PostAsync(client, "systemone", payload, key, ct);

    protected override Task<decimal?> DecisionCostAsync(HttpClient client, string model, JsonElement usage, CancellationToken ct)
        => CostAsync(model, "decision", Property(usage, "input_tokens"), ct);
}
