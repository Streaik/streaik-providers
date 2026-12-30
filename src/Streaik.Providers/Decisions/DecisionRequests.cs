using System.Globalization;
using System.Text.Json;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Vercel.Models;

namespace Streaik.Providers.Decisions;

public static class DecisionRequests
{
    internal static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "state", "questions", "safety_identifier", "safetyIdentifier", "prompt_cache_key", "prompt_cache_options", "stream" };

    public static void Validate(OpenAIDecisionRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Model) || request.Input is null || request.Questions is not { Count: > 0 })
            throw new ProviderRequestException("Decisions requires a model, input, and at least one question.");
        if (request.AdditionalProperties?.Keys.Any(Reserved.Contains) == true)
            throw new ProviderRequestException("Decision options cannot override request fields or enable streaming.");
        foreach (var question in request.Questions)
        {
            if (question?.InstructionContent is null || question.InstructionContent.Text is { } instructions && string.IsNullOrWhiteSpace(instructions))
                throw new ProviderRequestException("Every decision question requires instructions.");
            switch (question)
            {
                case OpenAIDecisionPredicateQuestion: break;
                case OpenAIDecisionChoiceQuestion choice when choice.Choices is { Count: > 0 }
                    && choice.Choices.All(x => x is not null && IsChoice(x.Value.Value))
                    && choice.Choices.Select(x => ChoiceKey(x.Value)).Distinct(StringComparer.Ordinal).Count() == choice.Choices.Count: break;
                case OpenAIDecisionScoreQuestion score when score.Levels is { Count: > 0 }
                    && score.Levels.All(x => !string.IsNullOrWhiteSpace(x?.Label))
                    && score.Levels.Select(x => x.Label).Distinct(StringComparer.Ordinal).Count() == score.Levels.Count: break;
                default: throw new ProviderRequestException("Decision choices and score levels must be nonempty and distinct.");
            }
        }
    }

    internal static void Validate(DecisionRequest request, bool requiresInstructions = true, bool supportsBox = false, bool hasNativeQuestions = false)
    {
        if (string.IsNullOrWhiteSpace(request.Model) || request.State is null || request.Questions is null || request.Questions.Count == 0 && !hasNativeQuestions)
            throw new ProviderRequestException("Decisions requires a model, state, and at least one question.");
        if (request.MaxOutputTokens is not null || request.Reasoning is not null)
            throw new ProviderRequestException("This Decisions provider does not support maxOutputTokens or reasoning.");
        foreach (var (id, question) in request.Questions)
        {
            if (string.IsNullOrWhiteSpace(id) || question is null || requiresInstructions && question.Instructions is null)
                throw new ProviderRequestException("Every decision question requires a nonempty ID and instructions.");
            if (supportsBox && question is DecisionBoxQuestion { Instructions: not null }) continue;
            if (question is not (DecisionBooleanQuestion or DecisionChoiceQuestion { Criteria.Count: > 0 } or DecisionScoreQuestion { Criteria.Count: > 0 }))
                throw new ProviderRequestException($"Unsupported question type or invalid criteria for '{id}'.");
        }
    }

    internal static OpenAIDecisionRequest ToOpenAI(DecisionRequest request, string provider, out JsonElement? rawInput, bool textAsMessage = false)
    {
        Validate(request);
        var input = textAsMessage && request.State is [DecisionTextPart] ? Messages(request.State) : OpenAIInput(request.State);
        rawInput = input.Items is null ? null : JsonSerializer.SerializeToElement(input, Json);
        var mapped = new OpenAIDecisionRequest
        {
            Model = request.Model,
            Input = input,
            Questions = request.Questions.Select(entry => MapQuestion(entry.Key, entry.Value)).ToArray()
        };
        foreach (var option in Options(request, provider))
        {
            switch (option.Name.ToLowerInvariant())
            {
                case "safety_identifier":
                case "safetyidentifier":
                    mapped.SafetyIdentifier = OptionString(option, allowNull: true);
                    break;
                case "prompt_cache_key":
                    mapped.PromptCacheKey = OptionString(option, allowNull: true);
                    break;
                case "prompt_cache_options":
                    try { mapped.PromptCacheOptions = option.Value.Deserialize<OpenAIDecisionPromptCacheOptions>(Json); }
                    catch (JsonException) { throw new ProviderRequestException("Invalid prompt_cache_options."); }
                    break;
                default:
                    if (Reserved.Contains(option.Name)) throw new ProviderRequestException("Decision options cannot override request fields or enable streaming.");
                    (mapped.AdditionalProperties ??= new(StringComparer.Ordinal))[option.Name] = option.Value;
                    break;
            }
        }
        Validate(mapped);
        return mapped;
    }

    internal static IEnumerable<JsonProperty> Options(DecisionRequest request, string provider)
    {
        if (request.ProviderOptions?.TryGetValue(provider, out var options) != true) yield break;
        if (options.ValueKind != JsonValueKind.Object) throw new ProviderRequestException($"providerOptions.{provider} must be an object.");
        foreach (var property in options.EnumerateObject()) yield return property;
    }

    // Native endpoints that accept structured evidence can keep a single JSON value as-is.
    internal static JsonElement State(DecisionRequest request, bool allowImages = true) => request.State switch
    {
        [DecisionJsonPart json] => json.Value,
        [DecisionTextPart text] => JsonSerializer.SerializeToElement(PartText(text), Json),
        _ => JsonSerializer.SerializeToElement(Messages(request.State, allowImages), Json)
    };

    internal static OpenAIDecisionInput OpenAIInput(IReadOnlyList<DecisionStatePart> state, bool allowImages = true) => state switch
    {
        [DecisionTextPart or DecisionJsonPart] => new(PartText(state[0])),
        _ => Messages(state, allowImages)
    };

    internal static OpenAIDecisionInput Messages(IReadOnlyList<DecisionStatePart> state, bool allowImages = true)
    {
        var content = new List<OpenAIDecisionInputPart>();
        foreach (var part in state)
        {
            if (part is DecisionFilePart file)
            {
                RejectPartOptions(file.ProviderOptions);
                if (file.Filename is { } filename) content.Add(new OpenAIDecisionInputText { Text = $"File: {filename}" });
                if (file.Data is not DecisionFileText)
                {
                    if (!allowImages) throw new ProviderRequestException("This Decisions provider does not support image file input.");
                    content.Add(new OpenAIDecisionInputImage { ImageUrl = InlineImage(file) });
                    continue;
                }
            }
            content.Add(new OpenAIDecisionInputText { Text = PartText(part, includeFilename: false) });
        }
        return new OpenAIDecisionInput(new OpenAIDecisionInputMessage[] { new() { Content = new(content) } });
    }

    internal static string PartText(DecisionStatePart part, bool includeFilename = true) => part switch
    {
        DecisionTextPart text => WithoutOptions(text.ProviderOptions, text.Text),
        DecisionJsonPart json => json.Value.GetRawText(),
        DecisionFilePart { Data: DecisionFileText text } file when file.MediaType is "text" or "application/json"
            || file.MediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
            => WithoutOptions(file.ProviderOptions, includeFilename && file.Filename is { } filename ? $"File: {filename}\n{text.Text}" : text.Text),
        _ => throw new ProviderRequestException("This Decisions provider does not support the file data or media type.")
    };

    private static string WithoutOptions(Dictionary<string, JsonElement>? options, string value)
    {
        RejectPartOptions(options);
        return value;
    }

    private static void RejectPartOptions(Dictionary<string, JsonElement>? options)
    {
        if (options is { Count: > 0 }) throw new ProviderRequestException("Decision state-part providerOptions are not supported by this provider.");
    }

    internal static string InlineImage(DecisionFilePart file)
    {
        var prefix = $"data:{file.MediaType};base64,";
        var url = file.Data switch
        {
            DecisionFileBytes bytes => prefix + bytes.Data,
            DecisionFileUrl remote => remote.OriginalUrl ?? remote.Url.OriginalString,
            _ => throw new ProviderRequestException("This Decisions provider does not support this file data type.")
        };
        if (!url.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !IsInlineImage(url))
            throw new ProviderRequestException("This Decisions provider requires valid inline base64 images.");
        return url;
    }

    internal static OpenAIDecisionQuestion MapQuestion(string id, DecisionQuestion question)
    {
        OpenAIDecisionQuestion result = question switch
        {
            DecisionBooleanQuestion { Criteria: null } => new OpenAIDecisionPredicateQuestion(),
            DecisionBooleanQuestion boolean => new OpenAIDecisionChoiceQuestion { Choices =
                [new() { Value = true, Description = Text(boolean.Criteria!.True) }, new() { Value = false, Description = Text(boolean.Criteria.False) }] },
            DecisionChoiceQuestion choice => new OpenAIDecisionChoiceQuestion { Choices = choice.Criteria
                .Select(x => new OpenAIDecisionChoice { Value = x.Key, Description = Text(x.Value) }).ToArray() },
            DecisionScoreQuestion score => new OpenAIDecisionScoreQuestion { Levels = score.Criteria
                .Select((x, i) => new OpenAIDecisionScoreLevel { Label = Index(i), Description = Text(x) }).ToArray() },
            _ => throw new ProviderRequestException("Unsupported decision question type.")
        };
        result.Name = id;
        result.Instructions = Text(question.Instructions)!;
        return result;
    }

    internal static string Index(int index) => index.ToString(CultureInfo.InvariantCulture);
    internal static bool IsChoice(JsonElement value) => value.ValueKind is JsonValueKind.String or JsonValueKind.True or JsonValueKind.False;
    internal static string ChoiceKey(OpenAIDecisionChoiceValue value) => value.Value.ValueKind == JsonValueKind.String
        ? "string:" + value.Value.GetString() : "boolean:" + value.Value.GetRawText();
    private static string? Text(DecisionInput? input) => input is null ? null : input.Value.ValueKind == JsonValueKind.String
        ? input.Value.GetString() : input.Value.GetRawText();
    private static string? OptionString(JsonProperty option, bool allowNull) => option.Value.ValueKind == JsonValueKind.String
        || allowNull && option.Value.ValueKind == JsonValueKind.Null ? option.Value.GetString()
        : throw new ProviderRequestException($"'{option.Name}' must be a string or null.");
    internal static bool IsInlineImage(string url)
    {
        var comma = url.IndexOf(',');
        if (!url.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) || comma <= "data:image/;base64".Length
            || !url.AsSpan(0, comma).EndsWith(";base64", StringComparison.OrdinalIgnoreCase)) return false;
        try { return Convert.FromBase64String(url[(comma + 1)..]).Length > 0; }
        catch (FormatException) { return false; }
    }
}
