using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class QuiverAIProvider : IResponsesProvider
{
    // Keep the shared Responses input union and its ordered items. Only send fields documented by Quiver.
    private static readonly HashSet<string> ResponseFields = new(StringComparer.Ordinal)
    {
        "model", "input", "instructions", "max_output_tokens", "max_tool_calls", "metadata", "parallel_tool_calls",
        "prompt_cache_key", "reasoning", "safety_identifier", "service_tier", "stream_options", "text", "tool_choice",
        "tools", "top_logprobs", "truncation", "temperature", "top_p", "presence_penalty", "frequency_penalty"
    };

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        var key = RequiredKey(credentials, Id);
        return await NativeHttp.PostAsync<Dictionary<string, JsonElement>, ResponseResult>(client, "responses", ResponsePayload(request, false),
            NativeHttp.Bearer(key), headers, ResponseJson.Default, ct);
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        var key = RequiredKey(credentials, Id);
        using var post = NativeHttp.Post("responses", ResponsePayload(request, true), NativeHttp.Bearer(key), headers, ResponseJson.Default, "text/event-stream");
        using var response = await NativeHttp.SendAsync(client, post, ct);
        await foreach (var (name, data) in NativeHttp.ReadNamedSseAsync(response, ct))
        {
            if (data == "[DONE]") break;
            var item = JsonSerializer.Deserialize<JsonElement>(data, ResponseJson.Default);
            var type = String(item, "type");
            if (name is "error" or "quiver_error" || type is "error" or "quiver_error")
            {
                yield return StreamError(item, key);
                yield break;
            }
            var part = item.Deserialize<ResponseStreamPart>(ResponseJson.Default) ?? throw new JsonException("Missing QuiverAI Responses event.");
            yield return part;
            if (part is ResponseCompleted or ResponseFailed or ResponseIncompleteEvent) yield break;
        }
        throw new IOException("QuiverAI did not send a terminal Responses event.");
    }

    private static Dictionary<string, JsonElement> ResponsePayload(ResponseRequest request, bool stream)
    {
        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        if (request.Store == true || request.Background == true || request.PreviousResponseId is not null || request.Conversation is not null
            || request.Input?.Items?.Any(item => item is ResponseItemReference) == true
            || Enabled("store") || Enabled("background") || Enabled("previous_response_id", false) || Enabled("conversation", false))
            throw new ProviderRequestException("QuiverAI Responses require inline history without storage or background execution.");
        if (request.Include is { Count: > 0 } || options.GetValueOrDefault("include") is var include
            && include.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
            && (include.ValueKind != JsonValueKind.Array || include.GetArrayLength() != 0))
            throw new ProviderRequestException("QuiverAI Responses do not support include selectors.");
        if (Enabled("allow_styles")) throw new ProviderRequestException("Streaik does not save QuiverAI styles.");
        if (request.Tools?.Any(tool => tool.Type is not ("function" or "custom")) == true)
            throw new ProviderRequestException("QuiverAI Responses support caller-executed function and custom tools only.", 422);

        var wire = JsonSerializer.SerializeToElement(request, ResponseJson.Default);
        var body = wire.EnumerateObject().Where(field => ResponseFields.Contains(field.Name) && field.Value.ValueKind != JsonValueKind.Null)
            .ToDictionary(field => field.Name, field => field.Value, StringComparer.Ordinal);
        // Scoped native options can supply documented configuration, but cannot replace the transcript or tools.
        foreach (var (field, value) in options)
            if (ResponseFields.Contains(field) && field is not ("model" or "input" or "tools" or "tool_choice") && value.ValueKind != JsonValueKind.Null)
                body.TryAdd(field, value);
        foreach (var (field, defaultValue) in new[] { ("temperature", 1d), ("top_p", 1d), ("presence_penalty", 0d) })
            if (body.TryGetValue(field, out var value) && value.ValueKind == JsonValueKind.Number
                && value.TryGetDouble(out var number) && number == defaultValue) body.Remove(field);
        var (operation, model) = SplitModel(request.Model ?? "");
        if (operation is not null || string.IsNullOrWhiteSpace(model)) throw new ProviderRequestException("QuiverAI Responses require a native model ID.");
        NativeMediaOptions.Set(body, "model", model);
        NativeMediaOptions.Set(body, "stream", stream);
        NativeMediaOptions.Set(body, "store", false);
        NativeMediaOptions.Set(body, "allow_styles", false);
        return body;

        bool Enabled(string name, bool boolean = true) => options.GetValueOrDefault(name).ValueKind is var kind
            && kind is not (JsonValueKind.Undefined or JsonValueKind.Null) && (!boolean || kind != JsonValueKind.False);
    }

    private static ResponseError StreamError(JsonElement frame, string key)
    {
        var safe = NativeMediaOptions.SafeResult(frame, key);
        var error = Property(safe, "error") is { ValueKind: JsonValueKind.Object } nested ? nested : safe;
        return new ResponseError
        {
            SequenceNumber = Property(safe, "sequence_number") is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out var sequence) ? sequence : 0,
            Code = String(error, "code"), Message = String(error, "message") ?? "QuiverAI stream failed.", Param = String(error, "param")
        };
    }
}
