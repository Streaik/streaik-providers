using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.Decisions.DecisionRequests;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class LaunchablesRegistration
{
    public static IServiceCollection AddLaunchables(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, LaunchablesProvider.Id, "https://api.launchables.ai/v1/");
        return services.AddProvider<LaunchablesProvider>(LaunchablesProvider.Id);
    }
}

internal sealed class LaunchablesProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : DirectSystemOneProvider(clients, credentials, Id)
{
    internal const string Id = "launchables";
    protected override bool SupportsImages => true;
    protected override bool RequiresInstructions => false;
    protected override bool ValidQuestionId(string value) => !string.IsNullOrWhiteSpace(value);
    protected override int QuestionLimit => 256;
    protected override int ChoiceLimit(string model) => 256;
    protected override int MaximumScoreLevels => 256;
    protected override int MinimumChoices => 1;
    protected override int MinimumScoreLevels => 1;
    protected override bool AdditionalResponseHeader(string name) => name.Equals("X-State-Truncated", StringComparison.OrdinalIgnoreCase);
    protected override string? ResponseId(JsonElement body, Dictionary<string, string?> headers) => headers.GetValueOrDefault("X-Request-Id");

    private static bool Hosted(string? id) => id is { Length: > 8 } && id.StartsWith("myles-g-", StringComparison.Ordinal);
    protected override Task ValidateModelAsync(string model, CancellationToken ct)
    {
        if (!Hosted(model)) throw new ProviderRequestException("Select a hosted Myles-G model.");
        return Task.CompletedTask;
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        var root = await NativeHttp.GetAsync<JsonElement>(client, "models", _ => { }, ct);
        var rows = Property(root, "data");
        if (rows.ValueKind != JsonValueKind.Array) rows = Property(root, "models");
        if (rows.ValueKind != JsonValueKind.Array) throw new JsonException("Missing Launchables catalog.");
        var seen = Array(Property(root, "retired")).Select(row => row.ValueKind == JsonValueKind.String ? row.GetString() : String(row, "id"))
            .ToHashSet(StringComparer.Ordinal);
        foreach (var row in rows.EnumerateArray())
            if (String(row, "id") is { } id && Hosted(id) && seen.Add(id))
                yield return new() { Id = id, Name = id, OwnedBy = String(row, "owned_by") ?? Id, Type = "decision" };
    }

    protected override bool AcceptsOption(JsonProperty option) => option.Name switch
    {
        "assets" => option.Value.ValueKind == JsonValueKind.Object,
        "image_budget" => option.Value.ValueKind == JsonValueKind.Number && option.Value.TryGetInt32(out var n) && n is 70 or 140 or 280,
        "systemone" => option.Value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        _ => false
    };

    protected override JsonElement BuildPayload(DecisionRequest request, JsonElement state, JsonElement images, JsonElement textState,
        Dictionary<string, object> questions)
    {
        if (request.Questions.Values.Sum(q => q switch { DecisionChoiceQuestion c => c.Criteria.Count, DecisionScoreQuestion s => s.Criteria.Count, _ => 2 }) > 4096)
            throw new ProviderRequestException("Launchables accepts up to 4096 options in total.");
        var body = new Dictionary<string, object> { ["model"] = request.Model, ["questions"] = questions };
        var assets = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var option in Options(request, Id))
        {
            if (option.Name == "image_budget") body[option.Name] = option.Value;
            if (option.Name != "assets") continue;
            foreach (var asset in option.Value.EnumerateObject())
            {
                if (string.IsNullOrWhiteSpace(asset.Name) || String(asset.Value, "type") != "image" || String(asset.Value, "format") is not ("jpeg" or "png")
                    || String(asset.Value, "data_base64") is not { Length: > 0 } data || !System.Buffers.Text.Base64.IsValid(data)
                    || !assets.TryAdd(asset.Name, asset.Value)) throw new ProviderRequestException("Invalid Launchables image asset.");
            }
        }
        if (assets.Count + (images.ValueKind == JsonValueKind.Array ? images.GetArrayLength() : 0) > 8)
            throw new ProviderRequestException("Launchables accepts up to eight images.");
        var references = new List<string>();
        var index = 0;
        foreach (var image in Array(images))
        {
            var url = image.ValueKind == JsonValueKind.String ? image.GetString() : null;
            if (url is null || !IsInlineImage(url)) throw new ProviderRequestException("Expected inline PNG or JPEG.");
            var comma = url.IndexOf(',');
            var format = url[..comma].ToLowerInvariant() switch
            {
                "data:image/png;base64" => "png", "data:image/jpeg;base64" => "jpeg",
                _ => throw new ProviderRequestException("Expected inline PNG or JPEG.")
            };
            string name;
            do { name = $"image_{index++}"; } while (assets.ContainsKey(name));
            references.Add(name);
            assets.Add(name, JsonSerializer.SerializeToElement(new { type = "image", format, data_base64 = url[(comma + 1)..] }));
        }
        if (assets.Count > 0) body["assets"] = assets;
        body["state"] = references.Count == 0 ? state : new { state, images = references };
        return JsonSerializer.SerializeToElement(body, WireJson);
    }

    protected override async Task<(JsonElement Body, Dictionary<string, string?> Headers)> PostDecisionAsync(DecisionRequest request,
        HttpClient client, JsonElement payload, string key, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var system = Options(request, Id).Any(p => p.Name == "systemone" && p.Value.ValueKind == JsonValueKind.True);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, WireJson);
        if (bytes.Length > 32 * 1024 * 1024) throw new ProviderRequestException("Launchables request exceeds 32 MiB.", 413);
        using var message = new HttpRequestMessage(HttpMethod.Post, system ? "systemone" : "decide") { Content = new ByteArrayContent(bytes) };
        message.Content.Headers.ContentType = new("application/json");
        NativeHttp.Bearer(key)(message.Headers);
        using var response = await NativeHttp.SendAsync(client, message, ct);
        var result = await NativeHttp.ReadAsync<JsonElement>(response, WireJson, ct);
        var metadata = response.Headers.ToDictionary(h => h.Key, h => (string?)string.Join(", ", h.Value), StringComparer.OrdinalIgnoreCase);
        return (result, metadata);
    }
}
