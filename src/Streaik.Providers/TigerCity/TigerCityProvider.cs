using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.TigerCity;

public static class TigerCityRegistration
{
    public static IServiceCollection AddTigerCity(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, TigerCityProvider.Id, "https://tigercity.ai/v1/");
        return services.AddProvider<TigerCityProvider>(TigerCityProvider.Id);
    }
}

internal sealed class TigerCityProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IResponsesProvider, IModelListingProvider, INativeChatOptionsProvider
{
    internal const string Id = "tigercity";
    private const string Generate = "generate_response";
    private const string InfoTool = "tigercity_info";
    private const int StreamLimit = 8_000_000;
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "messages", "input", "instructions", "stream", "stream_options", "tools", "tool_choice", "parallel_tool_calls",
        "functions", "function_call", "previous_response_id", "conversation", "store", "background"
    };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var key = credentials.GetApiKey(Id);
        if (string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var models = await NativeHttp.GetAsync<JsonElement>(client, "models", NativeHttp.Bearer(key), ct);
        if (models.ValueKind != JsonValueKind.Array) throw new JsonException("Missing TigerCity model array.");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in models.EnumerateArray())
        {
            var model = String(item, "id");
            if (string.IsNullOrWhiteSpace(model) || Property(item, "active").ValueKind == JsonValueKind.False || !seen.Add(model)) continue;
            yield return new() { Id = model, Name = String(item, "name") ?? model, Description = String(item, "description"),
                OwnedBy = String(item, "owned_by") ?? Id, Type = "language" };
        }
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = Prepare(request, stream: false);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var native = await NativeHttp.PostAsync<Dictionary<string, JsonElement>, JsonElement>(client, Generate, payload, NativeHttp.Bearer(key), headers, Json, ct);
        var raw = SafeObject(native, key);
        var writer = new AgentResponses(request.Model!, Id, String(raw, "id"));
        if (Failed(raw)) return writer.Failed(raw, Error(raw)).Response!;
        var text = String(Property(raw, "message"), "content") ?? throw new JsonException("Missing TigerCity assistant message.");
        writer.Add(writer.Message(text));
        return Result(writer, raw);
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var payload = Prepare(request, stream: true);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var outbound = NativeHttp.Post(Generate, payload, NativeHttp.Bearer(key), headers, Json, "application/x-ndjson");
        using var response = await NativeHttp.SendAsync(client, outbound, ct);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);

        var writer = new AgentResponses(request.Model!, Id);
        var text = new StringBuilder();
        var textIndex = -1;
        var remaining = StreamLimit;
        yield return writer.Created();
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            remaining -= line.Length + 1;
            if (remaining < 0) throw new IOException("TigerCity stream exceeds the size limit.");
            if (string.IsNullOrWhiteSpace(line)) continue;
            var frame = SafeObject(JsonSerializer.Deserialize<JsonElement>(line, Json), key);
            var type = String(frame, "type")?.ToLowerInvariant();
            if (Failed(frame) || type == "stop")
            {
                if (textIndex >= 0)
                    foreach (var part in writer.EndText(textIndex, text.ToString())) yield return part;
                var result = Result(writer, frame);
                yield return Failed(frame) ? writer.Failed(frame, Error(frame), result.NormalizedUsage)
                    : result.Status == "incomplete" ? writer.Incomplete(result) : writer.Finished(frame, result.NormalizedUsage);
                yield break;
            }
            if (type == "info")
            {
                var status = AgentWireMetadata.Activity(Id, $"tigercity-info-{Guid.NewGuid():N}", InfoTool, frame,
                    new { message = Property(frame, "message") is { ValueKind: not JsonValueKind.Undefined } message ? (JsonElement?)message : null });
                foreach (var part in writer.Tool(status)) yield return part;
            }
            else if (type == "delta" && String(frame, "delta") is { Length: > 0 } delta)
            {
                if (textIndex < 0)
                {
                    textIndex = writer.NextIndex;
                    foreach (var part in writer.StartText()) yield return part;
                }
                text.Append(delta);
                var partDelta = writer.TextDelta(textIndex, delta);
                partDelta.AdditionalProperties = NativeMediaOptions.Metadata(Id, frame);
                yield return partDelta;
            }
            else if (type != "delta") yield return writer.InProgress(frame);
        }
        if (textIndex >= 0)
            foreach (var part in writer.EndText(textIndex, text.ToString())) yield return part;
        yield return writer.Failed(new { }, "TigerCity stream ended without a stop event.");
    }

    private static Dictionary<string, JsonElement> Prepare(ResponseRequest request, bool stream)
    {
        var choice = request.ToolChoice is JsonElement { ValueKind: JsonValueKind.String } element ? element.GetString() : request.ToolChoice as string;
        if (request.Tools?.Count > 0 || request.ToolChoice is not null && choice is not ("auto" or "none"))
            throw new ProviderRequestException("TigerCity does not accept client tools.", 422);
        if (request.PreviousResponseId is not null || request.Conversation is not null)
            throw new ProviderRequestException("TigerCity requires inline conversation history.", 422);
        if (request.Text is { } options && String(Property(JsonSerializer.SerializeToElement(options, Json), "format"), "type") is { } format && format != "text")
            throw new ProviderRequestException("TigerCity supports text output only.", 422);

        var messages = new List<(string Role, string Content)>();
        Add("system", request.Instructions);
        Add("user", request.Input?.Text);
        foreach (var item in request.Input?.Items ?? [])
        {
            if (item is ResponseMcpCallItem { Name: InfoTool, ServerLabel: Id, Id: { } id }
                && id.StartsWith("tigercity-info-", StringComparison.Ordinal)) continue; // Status notifications are not model input.
            if (item is not ResponseInputMessage message) throw new ProviderRequestException("TigerCity accepts only text messages.", 422);
            var role = message.Role switch
            {
                ResponseRole.System or ResponseRole.Developer => "system", ResponseRole.User => "user", ResponseRole.Assistant => "assistant",
                _ => throw new ProviderRequestException("Unsupported TigerCity message role.", 422)
            };
            Add(role, message.Content.Text ?? string.Join("\n\n", (message.Content.Parts ?? []).Select(part => part switch
            {
                InputTextPart input => input.Text, OutputTextPart output => output.Text,
                _ => throw new ProviderRequestException("TigerCity accepts only text content.", 422)
            })));
        }
        if (messages.Count == 0) throw new ProviderRequestException("TigerCity requires a text message.");

        var payload = NativeMediaOptions.Read(Id, request.AdditionalProperties?.Where(pair => pair.Key is Id or "providerOptions" or "providerMetadata")
            .ToDictionary(), Controls, legacyMetadata: true);
        NativeMediaOptions.Set(payload, "model", request.Model);
        NativeMediaOptions.Set(payload, "messages", messages.Select(message => new { role = message.Role, content = message.Content }));
        NativeMediaOptions.Set(payload, "stream", stream);
        if (request.Temperature is { } temperature) NativeMediaOptions.Set(payload, "temperature", temperature);
        if (request.TopP is { } topP) NativeMediaOptions.Set(payload, "top_p", topP);
        return payload;

        void Add(string role, string? content)
        {
            if (string.IsNullOrWhiteSpace(content)) return;
            var index = role == "system" ? messages.FindIndex(message => message.Role == "system") : -1;
            if (index >= 0) messages[index] = (role, messages[index].Content + "\n\n" + content);
            else messages.Add((role, content));
        }
    }

    private static ResponseResult Result(AgentResponses writer, JsonElement raw)
    {
        var usage = Property(raw, "usage") is { ValueKind: JsonValueKind.Object } nativeUsage ? nativeUsage.Deserialize<ResponseUsage>(ResponseJson.Default) : null;
        if (usage is { TotalTokens: null } && (usage.InputTokens is not null || usage.OutputTokens is not null)
            && (long)(usage.InputTokens ?? 0) + (usage.OutputTokens ?? 0) is >= 0 and <= int.MaxValue and var total)
            usage.TotalTokens = (int)total;
        var reason = String(raw, "stop_reason")?.ToLowerInvariant() switch
        {
            "max_tokens" or "max_output_tokens" or "length" => "max_output_tokens", "content_filter" => "content_filter", _ => null
        };
        if (reason is null) return writer.Complete(raw, usage);
        var result = writer.Result("incomplete", raw, usage);
        result.IncompleteDetails = JsonSerializer.SerializeToElement(new { reason }, Json);
        return result;
    }

    private static bool Failed(JsonElement raw) => string.Equals(String(raw, "type"), "error", StringComparison.OrdinalIgnoreCase)
        || Property(raw, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.False);

    private static string Error(JsonElement raw) => ProviderErrorText.Sanitize(String(raw, "message") ?? String(raw, "error")
        ?? String(Property(raw, "error"), "message"), []) ?? "TigerCity generation failed.";

    private static JsonElement SafeObject(JsonElement raw, string key) => raw.ValueKind == JsonValueKind.Object
        ? NativeMediaOptions.SafeResult(raw, key) : throw new JsonException("TigerCity returned an invalid response object.");
}
