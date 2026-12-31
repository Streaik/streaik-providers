using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.Decisions.DecisionResults;

namespace Streaik.Providers.SystemOne;

public static class SystemOneProviderRegistration
{
    public static IServiceCollection AddSystemOne(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SystemOneProvider.Id, "https://system-one.dev/");
        return services.AddProvider<SystemOneProvider>(SystemOneProvider.Id, "Idempotency-Key");
    }
}

internal sealed class SystemOneProvider(IHttpClientFactory clients, IProviderCredentials credentials) : HostedSystemOneProvider(clients, credentials, Id)
{
    internal const string Id = "systemone";
    private const int MiB = 1024 * 1024;
    protected override string ModelsPath => "v1/models";
    protected override string ModelsField => "models";
    protected override bool SupportsImages => true;
    protected override bool RequiresInstructions => false; // The selected model enforces its own stricter rules.
    protected override int QuestionLimit => 32;
    protected override int MinimumChoices => 1;
    protected override int ChoiceLimit(string model) => 255;
    protected override int ChoiceNameLimit => 128;
    protected override bool ForwardDirectHeaders => true;
    protected override bool ValidQuestionId(string value) => !string.IsNullOrWhiteSpace(value);

    protected override Model? DescribeModel(JsonElement row)
        => String(row, "name") is { Length: > 0 } model && Property(Property(row, "capabilities"), "questions") is { ValueKind: JsonValueKind.Array } questions
            && questions.EnumerateArray().Any(kind => kind.ValueKind == JsonValueKind.String && kind.GetString() is "choice" or "score" or "noul")
            ? new() { Id = model, Name = String(row, "displayName") ?? model, Description = String(row, "description"), Type = "decision" } : null;

    protected override Task ValidateModelAsync(string model, CancellationToken ct)
        => model.Length <= 128 && !model.Any(char.IsControl) ? Task.CompletedTask
            : throw new ProviderRequestException("System One model IDs must be at most 128 characters without control characters.");

    protected override JsonElement BuildPayload(DecisionRequest request, JsonElement state, JsonElement images, JsonElement textState,
        Dictionary<string, object> questions)
    {
        if (state.ValueKind is not (JsonValueKind.String or JsonValueKind.Object or JsonValueKind.Array or JsonValueKind.Null))
            throw new ProviderRequestException("System One state must be text, an object, an array, or null.");
        var hasImages = images.ValueKind == JsonValueKind.Array && images.GetArrayLength() > 0;
        if (hasImages) ValidateImages(images);
        var payload = JsonSerializer.SerializeToElement(images.ValueKind == JsonValueKind.Array
            ? (object)new { model = request.Model, state, images, questions } : new { model = request.Model, state, questions }, WireJson);
        // The API applies the selected model's exact body limit, including for image-capable models with text-only state.
        if (Encoding.UTF8.GetByteCount(payload.GetRawText()) > 13 * MiB)
            throw new ProviderRequestException("System One requests cannot exceed 13 MiB of UTF-8 JSON.", 413);
        return payload;
    }

    internal static void ValidateImages(JsonElement images)
    {
        if (images.GetArrayLength() > 4) throw new ProviderRequestException("System One accepts at most four images.");
        var total = 0;
        foreach (var image in images.EnumerateArray())
        {
            string? mediaType = String(image, "mediaType");
            string? data = String(image, "base64");
            if (image.ValueKind == JsonValueKind.String && image.GetString() is { } url && url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                var separator = url.IndexOf(";base64,", StringComparison.OrdinalIgnoreCase);
                if (separator > 5) { mediaType = url[5..separator]; data = url[(separator + 8)..]; }
            }
            if (mediaType is not ("image/png" or "image/jpeg" or "image/webp") || string.IsNullOrEmpty(data))
                throw new ProviderRequestException("System One accepts only inline PNG, JPEG, or WebP images.");
            int length;
            try { length = Convert.FromBase64String(data).Length; }
            catch (FormatException) { throw new ProviderRequestException("Invalid System One image base64."); }
            if (length == 0) throw new ProviderRequestException("System One images cannot be empty.");
            if (length > 4 * MiB || (total += length) > 8 * MiB)
                throw new ProviderRequestException("System One images cannot exceed 4 MiB each or 8 MiB total.", 413);
        }
    }

    protected override string? ResponseId(JsonElement body, Dictionary<string, string?> headers) => headers.GetValueOrDefault("X-Request-Id");

    protected override bool AdditionalResponseHeader(string name) => name.ToLowerInvariant() is
        "x-upstream-request-id" or "x-typesafe-request-id" or "x-system-one-credits" or "x-idempotency-replayed"
        or "x-upstream-ratelimit-limit" or "x-upstream-ratelimit-remaining" or "x-upstream-ratelimit-reset"
        or "x-system-one-error-code" or "x-system-one-error-source";

    protected override async Task<(JsonElement Body, Dictionary<string, string?> Headers)> PostDecisionAsync(HttpClient client, JsonElement payload,
        string key, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var request = NativeHttp.Post(DecisionPath, payload, NativeHttp.Bearer(key), headers, WireJson, "application/json");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        await NativeHttp.EnsureSuccessAsync(response, request, client.DefaultRequestHeaders, ct,
            errorCode: _ => response.Headers.TryGetValues("X-System-One-Error-Code", out var codes) ? codes.FirstOrDefault() : null);
        var body = await NativeHttp.ReadAsync<JsonElement>(response, WireJson, ct);
        var metadata = response.Headers.Concat(response.Content.Headers).GroupBy(header => header.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => (string?)string.Join(", ", group.SelectMany(header => header.Value)), StringComparer.OrdinalIgnoreCase);
        return (body, metadata);
    }
}
