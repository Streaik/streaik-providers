using System.Text;
using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class CloudRakerProvider
{
    internal async Task<ExtractionResponse> ExtractAsync(ExtractionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var options = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, new HashSet<string>());
        var body = Options(options, "schema", "action", "hints", "instructions", "citations", "unit", "judge");
        if (body.Keys.Count(k => k is "schema" or "action" or "hints") > 1 ||
            body.GetValueOrDefault("judge").ValueKind == JsonValueKind.True && body.GetValueOrDefault("citations").ValueKind != JsonValueKind.True)
            throw new ProviderRequestException("Choose schema, action or hints. Judging requires citations.");
        if (!body.Keys.Any(k => k is "schema" or "action" or "hints"))
        {
            var properties = request.Fields.ToDictionary(pair => pair.Key, pair => Schema(pair.Value));
            body["schema"] = JsonSerializer.SerializeToElement(new { type = "object", properties }, Json);
        }
        var files = new List<Input>();
        for (var index = 0; index < request.State.Count; index++)
        {
            var part = request.State[index];
            if (part is DecisionFilePart file)
            {
                var name = file.Filename;
                var processing = file.ProviderOptions?.TryGetValue(Id, out var fields) == true ? String(fields, "processing") : null;
                files.Add(file.Data switch
                {
                    DecisionFileBytes data => new(name, file.MediaType, data.Data, Part: index),
                    DecisionFileText text => new(name ?? "document.txt", file.MediaType, Encode(text.Text), Part: index),
                    DecisionFileUrl url => new(name, Url: url.Url.AbsoluteUri, Processing: processing, Part: index),
                    DecisionFileReference reference when reference.Reference.TryGetValue(Id, out var id) => new(FileId: id, Part: index),
                    _ => throw new ProviderRequestException("Expected a CloudRaker file reference, URL or document.")
                });
            }
            else if (part is DecisionTextPart text) files.Add(new("document.txt", "text/plain", Encode(text.Text)));
            else if (part is DecisionJsonPart data) files.Add(new("document.json", "application/json", Encode(data.Value.GetRawText())));
            else throw new ProviderRequestException("Unsupported CloudRaker document.");
        }
        var result = await RunAsync("extract", files.ToArray(), body, headers, ct);
        var output = result.Output;
        var documents = Property(output, "documents");
        if (Property(output, "value").ValueKind == JsonValueKind.Undefined && documents.ValueKind != JsonValueKind.Array)
            throw new JsonException("Missing CloudRaker extraction result.");
        if (documents.ValueKind == JsonValueKind.Array && documents.GetArrayLength() == 1 && Property(output, "value").ValueKind == JsonValueKind.Undefined)
            output = documents[0];
        var values = Property(output, "value");
        if (values.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array)
            && (documents.ValueKind != JsonValueKind.Array || documents.GetArrayLength() == 0))
            throw new JsonException("Invalid CloudRaker extraction output.");
        var citations = Property(output, "citations");
        var answers = new Dictionary<string, ExtractionAnswer>(StringComparer.Ordinal);
        var warnings = new List<ExtractionWarning>();
        if (values.ValueKind != JsonValueKind.Object)
            warnings.Add(new() { Type = "other", Message = "Document and row results are preserved separately in CloudRaker metadata." });
        foreach (var (name, field) in request.Fields)
        {
            var value = Property(values, name);
            var evidence = Array(Property(citations, name)).ToArray();
            var absent = evidence.Any(e => Property(e, "notFound").ValueKind == JsonValueKind.True);
            var typed = new Dictionary<string, object?> { ["type"] = field.Type,
                ["value"] = absent || value.ValueKind == JsonValueKind.Undefined ? null : value };
            // A 0–5 judge score is not a V4 probability. Keep all evidence verbatim in the native output.
            if (!absent && field is not ExtractionListField && evidence is [var citation]
                && Property(citation, "uncited").ValueKind != JsonValueKind.True && String(citation, "fileId") is { } fileId
                && result.Parts.TryGetValue(fileId, out var part) && part >= 0)
                typed["source"] = new { type = "file", part };
            answers[name] = JsonSerializer.SerializeToElement(typed).Deserialize<ExtractionAnswer>() ?? throw new JsonException();
        }
        return new() { Answers = answers, Warnings = warnings, ProviderMetadata = NativeMediaOptions.Metadata(Id, result.Job),
            Response = new() { ModelId = request.Model, Timestamp = DateTimeOffset.UtcNow, Body = result.Job } };
    }

    private static string Encode(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

    private static object Schema(ExtractionField field)
    {
        var numeric = field is ExtractionPrecisionField { Integer: true } ? "integer" : "number";
        var description = new List<string>();
        if (field.Instructions != null) description.Add(field.Instructions.Value.ToString());
        if (field is ExtractionMeasuredField { Unit: { } unit }) description.Add($"Unit: {unit}.");
        if (field is ExtractionPrecisionField { Decimals: { } decimals }) description.Add($"Decimals: {decimals}.");
        if (field.Type is "date" or "time" or "datetime" or "duration") description.Add(field.Type);
        return new
        {
            type = field switch { ExtractionListField => "array", ExtractionMeasuredField => numeric, _ => "string" },
            items = field is ExtractionListField list ? new { type = list.Items == "number" ? numeric : "string" } : null,
            description = description.Count > 0 ? string.Join(' ', description) : null
        };
    }
}
