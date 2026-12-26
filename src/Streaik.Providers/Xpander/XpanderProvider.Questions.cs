using System.Text.Json;
using Streaik.Responses;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class XpanderProvider
{
    private sealed record Question(string Id, string Text, bool FreeText, bool Multiple, Dictionary<string, string> Options);
    private sealed record Pending(string Id, JsonElement Schema, Question[] Questions);

    private static Pending? PendingQuestion(JsonElement[] activity, string agent, string key)
    {
        // Only a documented persisted question card is actionable, not a live SSE notification or an approval.
        var resolved = activity.Where(item => Property(item, "answers").ValueKind == JsonValueKind.Array)
            .Select(item => String(item, "decision_id")).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var cards = activity.Where(item => String(item, "action") == "ask_user_questions"
            && String(item, "id") is { } id && !resolved.Contains(id)).ToArray();
        if (cards is not [var card] || String(card, "id") is not { Length: > 0 and <= 200 } decision
            || decision.Contains(key, StringComparison.Ordinal) || String(card, "agent_id") is { } owner && owner != agent) return null;

        var questions = new List<Question>();
        var properties = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var field in Array(Property(card, "questions")))
        {
            if (!ValidField(String(field, "id"), key) || String(field, "text") is not { Length: > 0 } text) return null;
            var id = String(field, "id")!;
            var title = String(field, "header") is { Length: > 0 } header ? header : text;
            var freeText = Property(field, "allow_free_text").ValueKind == JsonValueKind.True;
            var multiple = Property(field, "multi_select").ValueKind == JsonValueKind.True;
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var option in Array(Property(field, "options")))
            {
                var optionId = String(option, "id");
                if (!ValidField(optionId, key) || String(option, "label") is not { Length: > 0 } label
                    || !options.TryAdd(optionId!, Redact(label, key))) return null;
            }
            if (!freeText && options.Count == 0) return null;
            var schema = new Dictionary<string, object> { ["type"] = multiple ? "array" : "string", ["title"] = Redact(title, key), ["description"] = Redact(text, key) };
            var choices = new Dictionary<string, object> { ["type"] = "string" };
            if (options.Count > 0 && !freeText)
            {
                choices["enum"] = options.Keys.ToArray();
                choices["enumNames"] = options.Values.ToArray();
            }
            if (multiple) { schema["items"] = choices; schema["minItems"] = 1; schema["maxItems"] = options.Count + (freeText ? 1 : 0); }
            else foreach (var (name, value) in choices) schema[name] = value;
            if (!properties.TryAdd(id, schema)) return null;
            questions.Add(new(id, text, freeText, multiple, options));
        }
        if (questions.Count == 0) return null;
        var message = String(card, "description") is { Length: > 0 } description ? description : String(card, "title");
        return new(decision, Element(new { mode = "form", message = Redact(message is { Length: > 0 } ? message : questions[0].Text, key),
            requestedSchema = new { type = "object", properties, required = properties.Keys.ToArray() } }), questions.ToArray());
    }

    private static object ReadAnswers(SessionAgentReference previous, ResponseFunctionCallOutputItem answer, JsonElement snapshot, string key)
    {
        if (String(Property(snapshot, "execution"), "status") != "paused" || previous.State is not { } state
            || String(state, "call_id") != answer.CallId || PendingQuestion(LatestActivity(snapshot).ToArray(), previous.Model, key) is not { } card
            || card.Id != String(state, "decision_id"))
            throw new ProviderRequestException("The xpander question is no longer pending or does not match the protected receipt.", 409);
        if (answer.Output is not { Length: > 0 and <= 65536 } output) throw InvalidAnswers();
        JsonElement submission;
        try { submission = JsonSerializer.Deserialize<JsonElement>(output); }
        catch (JsonException) { throw InvalidAnswers(); }
        if (String(submission, "action") != "accept" || Property(submission, "content") is not { ValueKind: JsonValueKind.Object } content
            || content.EnumerateObject().Count() != card.Questions.Length
            || content.EnumerateObject().Select(field => field.Name).Distinct(StringComparer.Ordinal).Count() != card.Questions.Length)
            throw InvalidAnswers();

        var answers = new List<object>();
        foreach (var question in card.Questions)
        {
            var value = Property(content, question.Id);
            JsonElement[] values = question.Multiple && value.ValueKind == JsonValueKind.Array ? Array(value).ToArray()
                : !question.Multiple && value.ValueKind == JsonValueKind.String ? [value] : [];
            if (values.Length == 0 || values.Length > question.Options.Count + (question.FreeText ? 1 : 0)) throw InvalidAnswers();
            var selected = new List<string>();
            string? freeText = null;
            foreach (var item in values)
            {
                if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } text || string.IsNullOrWhiteSpace(text)) throw InvalidAnswers();
                if (question.Options.ContainsKey(text))
                {
                    if (selected.Contains(text, StringComparer.Ordinal)) throw InvalidAnswers();
                    selected.Add(text);
                }
                else if (question.FreeText && freeText is null) freeText = text;
                else throw InvalidAnswers();
            }
            answers.Add(new { question_id = question.Id, selected_option_ids = selected.Count == 0 ? null : selected, free_text = freeText });
        }
        return new { decision_id = card.Id, answers };
    }

    private static bool ValidField(string? value, string key) => value is { Length: > 0 and <= 200 } && !value.Any(char.IsControl)
        && !value.Contains(key, StringComparison.Ordinal) && value is not ("__proto__" or "prototype" or "constructor");

    private static ProviderRequestException InvalidAnswers() => new("Provide one valid answer for each pending xpander question.", 422);
}
