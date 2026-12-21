using System.Text.Json;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Dowse;

internal sealed partial class DowseProvider
{
    private sealed record Outcome(string Text, object[] Annotations, object Metadata, JsonElement Usage, string? Error = null);

    private static IEnumerable<ResponseStreamPart> Finish(AgentResponses wire, Outcome outcome, bool streaming)
    {
        var usage = outcome.Usage.ValueKind == JsonValueKind.Object ? new ResponseUsage { Raw = outcome.Usage,
            AdditionalProperties = outcome.Usage.EnumerateObject().ToDictionary(item => item.Name, item => item.Value) } : null;
        if (outcome.Error is { } error)
        {
            yield return wire.Failed(outcome.Metadata, error, usage);
            yield break;
        }
        if (streaming)
            foreach (var part in wire.Text(outcome.Text, outcome.Annotations)) yield return part;
        else wire.Add(wire.Message(outcome.Text, outcome.Annotations));
        yield return wire.Finished(outcome.Metadata, usage);
    }

    private static Outcome ExtractResult(JsonElement raw)
    {
        if (Property(raw, "results").ValueKind != JsonValueKind.Array) throw new JsonException("Dowse Extract did not return results.");
        var results = Items(raw, "results");
        var blocks = new List<string>();
        var annotations = new List<object>();
        var offset = 0;
        foreach (var result in results)
        {
            if (String(result, "content") is not { } content) continue;
            if (blocks.Count > 0) offset += 2;
            blocks.Add(content);
            if (Annotation(result, offset, offset + content.Length) is { } annotation) annotations.Add(annotation);
            offset += content.Length;
        }
        var usage = Property(raw, "usage");
        var message = ErrorMessage(raw) ?? (Items(raw, "failed_results").Length > 0 ? "Dowse could not extract any of the requested URLs." : "");
        return new(blocks.Count > 0 ? string.Join("\n\n", blocks) : message, annotations.ToArray(), new { raw, usage = Optional(usage) }, usage);
    }

    private static Outcome VisibilityResult(JsonElement raw, string engine)
    {
        var result = Property(Property(raw, "results"), engine);
        if (String(result, "status") is not { } status) throw new JsonException("Dowse Visibility did not return the selected engine.");
        var answer = engine == "google" ? Property(result, "ai_overview") : result;
        var answerText = String(answer, "markdown") ?? String(answer, "text") ?? "";
        var sources = Items(answer, "sources");
        var citations = Items(answer, "citations");
        var annotations = new List<object>();
        var linkedPositions = new HashSet<long>();
        foreach (var citation in citations)
        {
            var quote = String(citation, "text");
            var start = string.IsNullOrEmpty(quote) ? -1 : answerText.IndexOf(quote, StringComparison.Ordinal);
            var positions = Items(citation, "source_positions");
            foreach (var source in sources)
                if (CreditCount(source, "position") is { } position
                    && positions.Any(item => item.ValueKind == JsonValueKind.Number && item.TryGetInt64(out var number) && number == position)
                    && Annotation(source, Math.Max(start, 0), start < 0 ? answerText.Length : start + quote!.Length, citation) is { } annotation)
                {
                    annotations.Add(annotation);
                    linkedPositions.Add(position);
                }
        }
        foreach (var source in sources)
            if ((CreditCount(source, "position") is not { } position || !linkedPositions.Contains(position))
                && Annotation(source, 0, answerText.Length) is { } annotation) annotations.Add(annotation);

        var text = new System.Text.StringBuilder(answerText);
        var organic = Items(result, "organic");
        if (organic.Length > 0)
        {
            if (text.Length > 0) text.Append("\n\n");
            text.Append("## Web results");
            foreach (var item in organic)
            {
                text.Append("\n\n- ");
                var start = text.Length;
                text.Append(String(item, "title") ?? String(item, "domain") ?? String(item, "url") ?? "Untitled result");
                if (Annotation(item, start, text.Length) is { } annotation) annotations.Add(annotation);
                if (String(item, "snippet") is { Length: > 0 } snippet) text.Append(": ").Append(snippet);
            }
        }
        if (text.Length == 0 && status != "ok") text.Append(String(result, "message") ?? $"Dowse Visibility returned {status}.");
        var usage = Property(raw, "usage");
        return new(text.ToString(), annotations.ToArray(), new { engine, status, raw, usage = Optional(usage) }, usage);
    }

    private static object? Annotation(JsonElement source, int start, int end, JsonElement citation = default)
        => HttpUrl(String(source, "url")) is { } url ? new
        {
            type = "url_citation", url, title = String(source, "title") ?? url, start_index = start, end_index = end,
            raw = citation.ValueKind == JsonValueKind.Undefined ? source : citation
        } : null;

    private static JsonElement? Optional(JsonElement value) => value.ValueKind == JsonValueKind.Undefined ? null : value;

    private static long? CreditCount(JsonElement item, string field)
        => Property(item, field) is { ValueKind: JsonValueKind.Number } number && number.TryGetInt64(out var count) && count >= 0 ? count : null;
}
