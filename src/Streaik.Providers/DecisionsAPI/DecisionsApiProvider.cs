using System.Buffers.Text;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Vercel.Models;
using static Streaik.Providers.Decisions.DecisionRequests;
using static Streaik.Providers.Decisions.DecisionResults;

namespace Streaik.Providers.DecisionsAPI;

public static class DecisionsApiRegistration
{
    public static IServiceCollection AddDecisionsApi(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, DecisionsApiProvider.Id, "https://decisions-api.dev/");
        return services.AddProvider<DecisionsApiProvider>(DecisionsApiProvider.Id, "Idempotency-Key");
    }
}

internal sealed class DecisionsApiProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : SystemOneDecisionProvider(clients, credentials, Id)
{
    internal const string Id = "decisionsapi";
    private const int MiB = 1024 * 1024;
    private static readonly JsonSerializerOptions PayloadJson = new(Json) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    protected override JsonSerializerOptions WireJson => PayloadJson;

    // Platform capabilities, not the underlying OpenRouter or Vercel Gateway capabilities.
    private static bool SupportsImages(string model) => model is
        "baseten/groundhog-1" or "baseten/bison-1" or "baseten/joey-1" or "morph/reflex" or "microsoft/microsoft-decision-1.1"
        or "typesafe/jev-1.14" or "~typesafe/jev-latest" or "jev-latest"
        or "liquid/d1.1" or "liquid/d1-ultra" or "liquid/d1.2" or "liquid/d1.2-ultra" or "~liquid/d1-latest" or "~liquid/d1-ultra-latest"
        or "heygen/heygen-decision-1" or "heygen/heygen-decision-1-turbo" or "google/gemini-decision-1" or "nace-ai/drex-max-finance"
        or "respan/span-02" or "openai/gpt-6-luna-decisions" or "cloudflare/clef" or "cloudflare/clef-flash" or "cloudflare/clef-omni"
        or "perplexity/pplx-decider-v1.2" or "perplexity/pplx-decider-flash-v1.2" or "~perplexity/pplx-decider-latest" or "~perplexity/pplx-decider-flash-latest";

    internal static bool SupportsChoice(string model) => !IsSpan(model) && model != "respan/span-01-lite:free";
    protected override bool IsNoulOnly(string model) => !SupportsChoice(model);
    protected override bool UsesTextNoulCriteria(string model) => true;
    protected override int ChoiceLimit(string model) => model switch
    {
        "convaiinnovations/laya" or "convaiinnovations/laya-free" => 100,
        "upstage/solar-decide-flash" => 26,
        _ => base.ChoiceLimit(model)
    };

    protected override void MapOpenAIOptions(OpenAIDecisionRequest request, DecisionRequest mapped)
    {
        if (request.AdditionalProperties is not { Count: > 0 } extras) return;
        var options = new Dictionary<string, JsonElement>();
        foreach (var (name, value) in extras)
        {
            if (name == Id && value.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in value.EnumerateObject())
                    if (!options.TryAdd(property.Name, property.Value)) throw new ProviderRequestException("Duplicate Decisions API option.");
            }
            else if (!options.TryAdd(name, value)) throw new ProviderRequestException("Duplicate Decisions API option.");
        }
        mapped.ProviderOptions = new() { [Id] = JsonSerializer.SerializeToElement(options, Json) };
    }

    protected override JsonElement MapOpenAIState(JsonElement state)
    {
        if (state.ValueKind != JsonValueKind.Array) return state;
        var messages = state.EnumerateArray().ToArray();
        if (messages.Length == 1 && String(messages[0], "role") == "user")
        {
            var content = Property(messages[0], "content");
            if (content.ValueKind == JsonValueKind.String) return content;
            if (content.ValueKind == JsonValueKind.Array) return MapContent(content);
        }
        if (messages.Any(message => Property(message, "content") is { ValueKind: JsonValueKind.Array } parts
            && parts.EnumerateArray().Any(part => String(part, "type") == "input_image")))
            throw new ProviderRequestException("Use a single user message or the shared images option for Decisions API image input.", 422);
        return state; // Treat multi-message text and JSON as structured evidence, not as an upstream conversation.
    }

    private static JsonElement MapContent(JsonElement content)
    {
        var parts = content.EnumerateArray().ToArray();
        if (parts.Length == 1 && String(parts[0], "type") == "input_json") return Property(parts[0], "data");
        if (parts.All(part => String(part, "type") == "input_text"))
            return JsonSerializer.SerializeToElement(string.Join('\n', parts.Select(part => String(part, "text"))), PayloadJson);
        return JsonSerializer.SerializeToElement(parts.Select(part => String(part, "type") switch
        {
            "input_text" => (object)new { type = "text", text = String(part, "text") },
            "input_image" when String(part, "image_url") is { } url => new { type = "image_url", image_url = new { url } },
            "input_json" => new { type = "text", text = Property(part, "data").GetRawText() },
            _ => throw new ProviderRequestException("Decisions API accepts text, JSON and supported images.", 422)
        }).ToArray(), PayloadJson);
    }

    protected override (JsonElement State, JsonElement Images, JsonElement TextState) MapState(DecisionRequest request)
    {
        var images = default(JsonElement);
        var urls = new List<string>();
        foreach (var option in Options(request, Id))
        {
            if (option.Name != "images" || option.Value.ValueKind != JsonValueKind.Array || images.ValueKind != JsonValueKind.Undefined)
                throw new ProviderRequestException("Decisions API accepts only the native images array as a request option.");
            images = option.Value;
            foreach (var image in images.EnumerateArray())
                urls.Add(String(image, "url") ?? throw new ProviderRequestException("Decisions API images require a URL."));
        }

        var state = request.State switch
        {
            [DecisionJsonPart { Value.ValueKind: JsonValueKind.Object or JsonValueKind.Array or JsonValueKind.String } json] => json.Value,
            [DecisionTextPart text] => JsonSerializer.SerializeToElement(PartText(text), PayloadJson),
            _ => MapContent(Property(JsonSerializer.SerializeToElement(DecisionRequests.Messages(request.State, SupportsImages(request.Model)), Json)[0], "content"))
        };
        if (state.ValueKind is not (JsonValueKind.String or JsonValueKind.Object or JsonValueKind.Array))
            throw new ProviderRequestException("Decisions API state must be non-empty text, a JSON object or a JSON array.");
        var textState = state;
        if (state.ValueKind == JsonValueKind.Array)
        {
            var text = new List<JsonElement>();
            var containsImages = false;
            foreach (var item in state.EnumerateArray())
            {
                if (String(item, "type") == "image_url")
                {
                    containsImages = true;
                    var image = Property(item, "image_url");
                    urls.Add(String(image, "url") ?? throw new ProviderRequestException("Decisions API image_url parts require an image URL."));
                }
                else text.Add(item);
            }
            if (containsImages) textState = JsonSerializer.SerializeToElement(text, PayloadJson);
        }
        if (urls.Count > 0 && !SupportsImages(request.Model))
            throw new ProviderRequestException("This Decisions API model does not accept images.", 422);
        if (urls.Count > 4) throw new ProviderRequestException("Decisions API accepts up to four images.", 413);
        var total = urls.Sum(EmbeddedBytes);
        if (total > 8 * MiB) throw new ProviderRequestException("Decisions API allows 8 MiB of image data per request.", 413);
        return (state, images, textState);
    }

    private static int EmbeddedBytes(string url)
    {
        if (WebTaskInput.HttpUrl(url, httpsOnly: true) is not null) return 0; // Decisions API enforces its download host and remote image limits.
        var index = url.IndexOf(',');
        if (index < 0 || !new[] { "data:image/png;base64", "data:image/jpeg;base64", "data:image/webp;base64" }
            .Contains(url[..index], StringComparer.OrdinalIgnoreCase) || !Base64.IsValid(url.AsSpan(index + 1), out var bytes) || bytes == 0)
            throw new ProviderRequestException("Decisions API images must be HTTPS URLs or PNG, JPEG or WebP base64 data URLs.", 422);
        if (bytes > 4 * MiB) throw new ProviderRequestException("Decisions API allows 4 MiB per image.", 413);
        return bytes; // The API verifies image format, dimensions and remote sizes after decoding or downloading.
    }

    protected override JsonElement BuildPayload(string model, JsonElement state, JsonElement images, JsonElement textState, Dictionary<string, object> questions)
    {
        var text = JsonSerializer.SerializeToElement(textState, PayloadJson).GetRawText();
        var questionsBytes = JsonSerializer.SerializeToUtf8Bytes(questions, PayloadJson).Length;
        var textBytes = Encoding.UTF8.GetByteCount(text);
        if (textBytes + questionsBytes > 32 * 1024 || (model is "cloudflare/clef" or "cloudflare/clef-flash" && textBytes > 2_000))
            throw new ProviderRequestException("Decisions API text state or questions exceed the model's size limit.", 413);
        var payload = images.ValueKind == JsonValueKind.Undefined
            ? JsonSerializer.SerializeToElement(new { model, state, questions }, PayloadJson)
            : JsonSerializer.SerializeToElement(new { model, state, questions, images }, PayloadJson);
        if (Encoding.UTF8.GetByteCount(payload.GetRawText()) > 13 * MiB)
            throw new ProviderRequestException("Decisions API payloads are limited to 13 MiB.", 413);
        return payload;
    }
}
