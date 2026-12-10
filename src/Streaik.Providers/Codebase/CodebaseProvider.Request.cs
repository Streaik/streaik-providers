using System.Text.Json;
using Streaik.Responses;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class CodebaseProvider
{
    private static Plan Prepare(ResponseRequest request, IReadOnlyDictionary<string, string> headers)
    {
        if (request.Model is not { } local || !local.StartsWith(ModelPrefix, StringComparison.Ordinal) || !ValidModel(local[ModelPrefix.Length..]))
            throw new ProviderRequestException("Select codebase/build/auto or codebase/build/{modelId}.", 404);
        var model = local[ModelPrefix.Length..];
        var choice = request.ToolChoice is JsonElement { ValueKind: JsonValueKind.String } element ? element.GetString() : request.ToolChoice as string;
        if (request.Tools?.Any() == true || request.ToolChoice is not null && choice is not ("auto" or "none")
            || request.Text is not null || request.PreviousResponseId is not null)
            throw new ProviderRequestException("Codebase builds use executor receipts, not client tools, response formats, or previous_response_id.", 422);

        var extra = request.AdditionalProperties;
        var scoped = extra?.GetValueOrDefault(Id) ?? default;
        var native = Property(extra?.GetValueOrDefault("providerOptions") ?? default, Id);
        var options = NativeMediaOptions.Read(Id, extra, Reserved);
        var previous = Restore(request) ?? FindReceipt(native) ?? FindReceipt(scoped);
        var gateway = Take(options, "gateway");
        if (gateway.ValueKind is not (JsonValueKind.Object or JsonValueKind.Undefined))
            throw new ProviderRequestException("Codebase gateway options must be an object.");
        var operation = ReadString(Property(gateway, "operation"), "gateway.operation") ?? "build";
        if (operation is not ("build" or "retry" or "status")) throw new ProviderRequestException("Codebase gateway.operation must be build, retry, or status.");
        if (operation != "build" && previous is null) throw new ProviderRequestException("Codebase retry and status require a prior executor receipt.");

        // Retain the legacy Idempotency-Key aliases without accepting arbitrary outbound headers.
        var idempotency = ReadString(Take(options, "idempotency_key"), "idempotency_key")
            ?? LegacyIdempotency(native) ?? LegacyIdempotency(scoped)
            ?? headers.FirstOrDefault(header => header.Key.Equals(Idempotency, StringComparison.OrdinalIgnoreCase)).Value
            ?? Guid.NewGuid().ToString("N");
        if (idempotency.Length is < 1 or > 255 || idempotency.Any(c => c < '!' || c > '~'))
            throw new ProviderRequestException("Codebase Idempotency-Key must contain 1–255 printable ASCII characters without spaces.");
        var wait = Interval(gateway, "wait_seconds", 1800, 86400);
        var poll = Interval(gateway, "poll_seconds", 2, 30);

        var suppliedModel = ReadString(Take(options, "model"), "model");
        if (suppliedModel is not null && suppliedModel != model)
            throw new ProviderRequestException("Codebase options model conflicts with the selected build model.");
        var suppliedProject = ReadString(Take(options, "projectId"), "projectId");
        if (suppliedProject is not null && (!ValidId(suppliedProject) || previous is not null && suppliedProject != previous.ProjectId))
            throw new ProviderRequestException("Invalid Codebase projectId or conflict with the latest executor receipt.");

        if (operation == "retry" && options.Count != 0)
            throw new ProviderRequestException("Codebase retry only supports a replacement prompt.");
        if (operation == "build")
        {
            options["model"] = ToElement(model);
            if ((previous?.ProjectId ?? suppliedProject) is { } project) options["projectId"] = ToElement(project);
        }
        if (operation != "status") options["prompt"] = ToElement(Prompt(request, previous is not null));
        return new(model, operation, previous, options, idempotency, wait, poll);
    }

    private static string Prompt(ResponseRequest request, bool continuing)
    {
        List<string?> texts = [request.Instructions];
        if (request.Input?.Text is { } simple) texts.Add(simple);
        var items = request.Input?.Items?.ToList() ?? [];
        var start = continuing ? items.FindLastIndex(item => !IsPrompt(item)) + 1 : 0;
        foreach (var message in items.Skip(start).Where(IsPrompt).Cast<ResponseInputMessage>())
            if (message.Content.Text is { } text) texts.Add(text);
            else
                foreach (var part in message.Content.Parts ?? [])
                    texts.Add(part is InputTextPart input ? input.Text : throw new ProviderRequestException("Codebase builds accept text instructions only.", 422));
        var prompt = string.Join("\n\n", texts.Where(text => !string.IsNullOrWhiteSpace(text)));
        return prompt.Length > 0 ? prompt : throw new ProviderRequestException("Codebase requires new text instructions.");
    }

    private static bool IsPrompt(ResponseInputItem item)
        => item is ResponseInputMessage { Role: ResponseRole.User or ResponseRole.System or ResponseRole.Developer };

    private static State? Restore(ResponseRequest request)
    {
        foreach (var item in (request.Input?.Items ?? []).Reverse())
        {
            var output = item switch
            {
                ResponseMcpCallItem { ServerLabel: Id, Name: ReceiptTool, Id: { } id, Output: { } value, Status: "completed" }
                    when id.StartsWith(ReceiptPrefix, StringComparison.Ordinal) => value,
                ResponseFunctionCallOutputItem { CallId: { } id, Status: not "failed" } result
                    when id.StartsWith(ReceiptPrefix, StringComparison.Ordinal) => result.StructuredOutput ?? ToElement(result.Output),
                _ => default
            };
            if (FindReceipt(output) is { } state) return state;
        }
        return null;
    }

    private static State? FindReceipt(JsonElement value, int depth = 0)
    {
        if (depth > 5) return null;
        if (value.ValueKind == JsonValueKind.String)
        {
            try { using var parsed = JsonDocument.Parse(value.GetString()!); return FindReceipt(parsed.RootElement, depth + 1); }
            catch (JsonException) { return null; }
        }
        if (value.ValueKind != JsonValueKind.Object) return null;
        if (String(value, "type") == ReceiptType && String(value, "provider") == Id)
            return ReadState(value) ?? throw new ProviderRequestException("Codebase executor receipt must contain a valid projectId and sessionId.");
        foreach (var name in new[] { "structuredContent", "structured_content", "receipt" })
            if (FindReceipt(Property(value, name), depth + 1) is { } state) return state;
        return null;
    }

    private static JsonElement Take(Dictionary<string, JsonElement> options, string name)
    {
        var aliases = options.Keys.Where(key => key.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (aliases.Length > 1) throw new ProviderRequestException($"Duplicate Codebase '{name}' option.");
        return aliases is [var alias] && options.Remove(alias, out var value) ? value : default;
    }

    private static string? LegacyIdempotency(JsonElement options)
    {
        var headers = Property(options, "headers");
        return headers.ValueKind == JsonValueKind.Object ? ReadString(headers.EnumerateObject()
            .FirstOrDefault(header => header.Name.Equals(Idempotency, StringComparison.OrdinalIgnoreCase)).Value,
            "headers.Idempotency-Key") : null;
    }

    private static string? ReadString(JsonElement value, string name) => value.ValueKind switch
    {
        JsonValueKind.Undefined or JsonValueKind.Null => null,
        JsonValueKind.String => value.GetString(),
        _ => throw new ProviderRequestException($"Codebase '{name}' must be a string.")
    };

    private static TimeSpan Interval(JsonElement gateway, string name, double fallback, double max)
    {
        var value = Property(gateway, name);
        if (value.ValueKind == JsonValueKind.Undefined) return TimeSpan.FromSeconds(fallback);
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var seconds) || !double.IsFinite(seconds) || seconds < .01 || seconds > max)
            throw new ProviderRequestException($"Codebase gateway.{name} must be between 0.01 and {max} seconds.");
        return TimeSpan.FromSeconds(seconds);
    }

    private static string? ScalarString(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
