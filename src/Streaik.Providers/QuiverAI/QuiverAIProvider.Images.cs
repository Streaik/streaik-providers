using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class QuiverAIProvider
{
    private const string IconGeneration = "icons/generations", IconEditing = "icons/edits", SvgEditing = "svgs/edits", SvgAnimation = "svgs/animations";
    private const int SvgSourceLimit = 4_000_000;
    private static readonly string[] Sampling = ["temperature", "top_p", "presence_penalty"];

    internal static bool IsEditOperation(string model) => SplitModel(model).Operation is SvgVectorize or SvgEdit or SvgAnimate or IconEdit;

    private static void KeepFields(Dictionary<string, JsonElement> body, params string[] fields)
    {
        foreach (var key in body.Keys.ToArray())
            if (key is not ("model" or "stream") && !fields.Contains(key, StringComparer.Ordinal)) body.Remove(key);
    }

    private async Task ApplySamplingAsync(string path, Dictionary<string, JsonElement> body, CancellationToken ct)
    {
        if (path is not (Generation or Vectorization)) return;
        var controls = body.Keys.Where(field => Sampling.Contains(field, StringComparer.OrdinalIgnoreCase)).ToArray();
        if (controls.Length == 0) return;
        var supported = Property(await CatalogModelAsync(body["model"].GetString()!, ct), "supported_sampling_parameters");
        if (supported.ValueKind != JsonValueKind.Array) return;
        foreach (var field in controls)
            if (!supported.EnumerateArray().Any(value => value.ValueKind == JsonValueKind.String && value.ValueEquals(field))) body.Remove(field);
    }

    private static async Task<(string Path, Dictionary<string, JsonElement> Body)> NativeEditPayload(
        OpenAIImageEditRequest request, string operation, bool stream, CancellationToken ct)
    {
        var icon = operation == IconEdit;
        // Only Icons edit accepts SVG root attributes. Native SVG edit uses its own settings contract.
        var body = CommonPayload(request.Model, icon ? request.Size : null, request.AdditionalProperties, stream);
        KeepFields(body, operation switch
        {
            IconEdit => ["svg_source", "attributes", "reasoning_effort", "references", "settings", "stroke"],
            SvgAnimate => ["svg_source", "max_output_tokens", "reasoning_effort", "temperature"],
            _ => ["svg", "svg_source", "max_review_steps", "reasoning_effort", "reference_images", "settings"]
        });
        var inline = body.GetValueOrDefault("svg");
        var source = body.GetValueOrDefault("svg_source");
        var count = (request.Images?.Length ?? 0) + (request.ImageFiles?.Length ?? 0)
            + (inline.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? 0 : 1)
            + (source.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? 0 : 1);
        if (count != 1) throw new ProviderRequestException("QuiverAI edit requires exactly one SVG source.");
        if (inline.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
            && (inline.ValueKind != JsonValueKind.String || inline.GetString()!.Length is < 1 or > 1_000_000))
            throw new ProviderRequestException("QuiverAI inline SVG must be between 1 and 1000000 characters.");
        if (source.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
        {
            var url = String(source, "url");
            var encoded = String(source, "base64");
            if ((url is null) == (encoded is null) || url is not null
                && (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")))
                throw new ProviderRequestException("QuiverAI svg_source requires an HTTP(S) URL or base64 SVG.");
            if (encoded is not null) NativeMediaOptions.Set(body, "svg_source", new { base64 = StripDataUrl(encoded, SvgSourceLimit) });
        }
        else if (request.Images?.FirstOrDefault() is { } image)
        {
            if (image.ImageUrl is not { Length: > 0 } reference) throw new ProviderRequestException("QuiverAI requires inline SVG or a URL, not a file ID.");
            var input = ImageInput(reference);
            if (input.TryGetValue("base64", out var encoded) && Base64Size(encoded) > SvgSourceLimit)
                throw new ProviderRequestException("SVG exceeds the inline size limit.", 413);
            NativeMediaOptions.Set(body, "svg_source", input);
        }
        else if (request.ImageFiles?.FirstOrDefault() is { } file)
        {
            await using var input = file.OpenReadStream();
            NativeMediaOptions.Set(body, "svg_source", new { base64 = await BoundedBase64Async(input, SvgSourceLimit, ct) });
        }

        var prompt = !string.IsNullOrWhiteSpace(request.Prompt);
        var stroke = body.GetValueOrDefault("stroke");
        var hasStroke = stroke.ValueKind == JsonValueKind.Object && stroke.EnumerateObject().Any();
        var viewBox = Property(body.GetValueOrDefault("attributes"), "viewBox").ValueKind == JsonValueKind.Object;
        if (icon && (prompt && hasStroke || !prompt && !hasStroke && !viewBox))
            throw new ProviderRequestException("QuiverAI icon edit requires prompt, stroke, or viewBox. Send prompt and stroke separately.");
        if (operation == SvgEdit && !prompt) throw new ProviderRequestException("QuiverAI SVG edit requires a prompt.");
        if (prompt) NativeMediaOptions.Set(body, "prompt", request.Prompt);
        return (operation switch { IconEdit => IconEditing, SvgAnimate => SvgAnimation, _ => SvgEditing }, body);
    }
}
