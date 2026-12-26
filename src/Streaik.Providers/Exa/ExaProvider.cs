using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.Exa;

public static class ExaRegistration
{
    public static IServiceCollection AddExa(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ExaProvider.Id, "https://api.exa.ai/");
        PublicMediaDelivery.AddClient(services, ExaProvider.Assets);
        return services.AddProvider<ExaProvider>(ExaProvider.Id);
    }
}

internal sealed partial class ExaProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "exa", Assets = "exa-assets";
    private static readonly HashSet<string> SearchTypes = new(StringComparer.Ordinal)
    { "auto", "lite", "neural", "keyword", "hybrid", "fast", "deep-lite", "deep", "deep-reasoning", "instant" };
    private const string Contents = "contents";

    private static readonly HashSet<string> ReservedFields = new(StringComparer.OrdinalIgnoreCase)
    { "model", "stream", "query" };

    internal static bool IsContentsModel(string? model) => string.Equals(model?.Trim(), Contents, StringComparison.OrdinalIgnoreCase);

    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct) => StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct);

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await foreach (var part in RunAsync(request, false, ct))
        {
            if (part is ResponseCompleted { Response: { } completed }) return completed;
            if (part is ResponseFailed { Response: { } failed }) return failed;
            if (part is ResponseIncompleteEvent { Response: { } incomplete }) return incomplete;
        }
        throw new IOException("Exa did not return a terminal result.");
    }

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => RunAsync(request, true, ct);

    private async IAsyncEnumerable<ResponseStreamPart> RunAsync(ResponseRequest request, bool streaming, [EnumeratorCancellation] CancellationToken ct)
    {
        var model = request.Model?.Trim().ToLowerInvariant();
        if (model is null or "" or "exa") model = "auto";
        var agent = model == "agent";
        var answer = model == "answer";
        var contents = model == Contents;
        if (!agent && !answer && !contents && !SearchTypes.Contains(model))
            throw new ProviderRequestException("Unsupported Exa model.", 422);
        var (payload, beta) = Prepare(request, model, streaming);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        var token = deadline.Token;
        var writer = new AgentResponses(model, Id);
        var upstreamStreaming = streaming && !contents;
        if (upstreamStreaming) yield return writer.Created();
        if (agent)
        {
            await foreach (var part in RunAgentAsync(client, key, beta, payload, streaming, writer, token)) yield return part;
            yield break;
        }

        var collected = new SearchResult();
        var textIndex = writer.NextIndex;
        var text = new StringBuilder();
        using var outbound = NativeHttp.Post(answer ? "answer" : contents ? Contents : "search", payload, h => h.Add("x-api-key", key),
            new Dictionary<string, string>(), Json, upstreamStreaming ? "text/event-stream" : "application/json");
        using var response = await NativeHttp.SendAsync(client, outbound, token);
        if (upstreamStreaming && response.Content.Headers.ContentType?.MediaType == "text/event-stream")
        {
            await foreach (var (name, data) in NativeHttp.ReadNamedSseAsync(response, token))
            {
                if (data == "[DONE]") break;
                var raw = ReadFrame(data, key);
                collected.AddFrame(raw, name, data.Length);
                if (name == "error" || Property(raw, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                {
                    if (text.Length > 0)
                        foreach (var part in writer.EndText(textIndex, text.ToString(), collected.Annotations(text.Length))) yield return part;
                    var failed = writer.Failed(collected.Metadata(model), Error(raw, "Exa stream failed."), collected.Usage());
                    collected.WithCost(failed.Response!);
                    yield return failed;
                    yield break;
                }
                if (StreamDelta(raw, answer) is not { Length: > 0 } delta) continue;
                if (text.Length == 0)
                    foreach (var part in writer.StartText()) yield return part;
                if (text.Length + delta.Length > 4_000_000) throw new IOException("Exa streamed text exceeds the size limit.");
                text.Append(delta);
                yield return writer.TextDelta(textIndex, delta);
            }
            if (collected.Raw.ValueKind == JsonValueKind.Undefined) throw new IOException("Exa returned an empty event stream.");
        }
        else
        {
            var raw = await ReadResultAsync(response, key, token);
            collected.Add(raw);
            // Contents is JSON-only upstream, even when the caller uses a streaming protocol.
            if (streaming && contents) yield return writer.Created();
            if (Property(raw, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            {
                var failed = writer.Failed(collected.Metadata(model), Error(raw, "Exa request failed."), collected.Usage());
                collected.WithCost(failed.Response!);
                yield return failed;
                yield break;
            }
        }

        var output = text.Length > 0 ? text.ToString() : collected.Output(answer);
        var annotations = collected.Annotations(output.Length);
        if (streaming && text.Length > 0)
            foreach (var part in writer.EndText(textIndex, output, annotations)) yield return part;
        else if (streaming && (output.Length > 0 || annotations.Length > 0))
            foreach (var part in writer.Text(output, annotations)) yield return part;
        else if (output.Length > 0 || annotations.Length > 0)
            writer.Add(writer.Message(output, annotations));
        var completed = writer.Finished(collected.Metadata(model), collected.Usage());
        collected.WithCost(completed.Response!);
        yield return completed;
    }

    private static (Dictionary<string, JsonElement> Payload, string? Beta) Prepare(ResponseRequest request, string model, bool stream)
    {
        var agent = model == "agent";
        var answer = model == "answer";
        var contents = model == Contents;
        var choice = request.ToolChoice is JsonElement { ValueKind: JsonValueKind.String } value ? value.GetString() : request.ToolChoice as string;
        if (request.Tools?.Any() == true || request.ToolChoice is not null && choice is not ("none" or "auto"))
            throw new ProviderRequestException("Exa uses its native search and agent capabilities, not client tools.", 422);
        var messages = (request.Input?.Items ?? []).OfType<ResponseInputMessage>().ToArray();
        if (contents)
            return (PrepareContents(request, messages.LastOrDefault(m => m.Role == ResponseRole.User)), null);

        var query = messages.Where(m => m.Role == ResponseRole.User).Select(Text).LastOrDefault(t => !string.IsNullOrWhiteSpace(t));
        query ??= request.Input?.Text;
        if (!agent && string.IsNullOrWhiteSpace(query))
            query = messages.Select(Text).LastOrDefault(t => !string.IsNullOrWhiteSpace(t)) ?? request.Instructions;

        var payload = Read(Id, request.AdditionalProperties, ReservedFields);
        if (string.IsNullOrWhiteSpace(query)) throw new ProviderRequestException("Exa requires a non-empty text query.", 422);
        var schema = request.Text is { } config ? Property(Property(JsonSerializer.SerializeToElement(config, Json), "format"), "schema") : default;
        if (schema.ValueKind == JsonValueKind.Object) Set(payload, "outputSchema", schema);
        Set(payload, "query", query);
        if (!agent) Set(payload, "stream", stream);
        if (answer)
        {
            if (!payload.ContainsKey("text")) Set(payload, "text", true);
            return (payload, null);
        }

        var system = string.Join("\n\n", new[] { request.Instructions }.Concat(messages
            .Where(m => m.Role is ResponseRole.System or ResponseRole.Developer).Select(Text)).Where(t => !string.IsNullOrWhiteSpace(t)));
        if (system.Length > 0 && !payload.ContainsKey("systemPrompt")) Set(payload, "systemPrompt", system);
        if (!agent)
        {
            payload.Remove("type");
            Set(payload, "type", model);
            if (!payload.ContainsKey("contents")) Set(payload, "contents", new { highlights = true, text = false });
            return (payload, null);
        }

        string? beta = null;
        foreach (var field in new[] { "exaBeta", "exa_beta", "beta" })
            if (payload.Remove(field, out var option) && option.ValueKind == JsonValueKind.String) beta ??= option.GetString();
        foreach (var field in new[] { "capture", "backend_capture", "previousRunId" }) payload.Remove(field);
        return (payload, beta);

        static string Text(ResponseInputMessage message) => message.Content.Text ?? string.Join('\n',
            (message.Content.Parts ?? []).Select(p => p switch
            {
                InputTextPart input => input.Text, OutputTextPart output => output.Text,
                _ => throw new ProviderRequestException("Exa accepts only text input.", 422)
            }));
    }

    private static Dictionary<string, JsonElement> PrepareContents(ResponseRequest request, ResponseInputMessage? user)
    {
        var payload = Read(Id, request.AdditionalProperties, ReservedFields);
        var urls = new List<string>();
        foreach (var alias in new[] { "url", "urls" })
            foreach (var key in payload.Keys.Where(name => name.Equals(alias, StringComparison.OrdinalIgnoreCase)).ToArray())
                if (payload.Remove(key, out var value)) urls.AddRange(Urls(value));
        foreach (var part in user?.Content.Parts ?? [])
        {
            if (part is InputFilePart { FileUrl: { } fileUrl }) urls.Add(RequireContentsUrl(fileUrl));
            else if (WebTaskInput.HttpUrl(part switch
            {
                InputFilePart file => file.FileData, InputImagePart image => image.ImageUrl, _ => null
            }) is { } link) urls.Add(link);
        }
        if (urls.Count > 0) Set(payload, "urls", urls.Distinct(StringComparer.Ordinal).ToArray());

        var idKeys = payload.Keys.Where(name => name.Equals("ids", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (idKeys.Length > 1) throw new ProviderRequestException("Specify Exa contents ids only once.", 422);
        if (idKeys.Length == 1)
        {
            payload.Remove(idKeys[0], out var ids);
            if (ids.ValueKind != JsonValueKind.Array || ids.GetArrayLength() == 0
                || ids.EnumerateArray().Any(id => id.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(id.GetString())))
                throw new ProviderRequestException("Exa contents ids must be a non-empty array of strings.", 422);
            payload["ids"] = ids;
        }
        if (urls.Count == 0 && idKeys.Length == 0)
            throw new ProviderRequestException("Exa contents requires at least one URL or ID.", 422);
        return payload;
    }

    private static IEnumerable<string> Urls(JsonElement value)
    {
        if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) yield break;
        foreach (var item in value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToArray() : [value])
            yield return RequireContentsUrl(item.ValueKind == JsonValueKind.String ? item.GetString() : null);
    }

    private static string RequireContentsUrl(string? url) => WebTaskInput.HttpUrl(url)
        ?? throw new ProviderRequestException("Exa contents URLs must be HTTP(S) URLs without credentials.", 422);

    private static JsonElement ReadFrame(string data, string key) => SafeObject(JsonSerializer.Deserialize<JsonElement>(data, Json), key);
    private static async Task<JsonElement> ReadResultAsync(HttpResponseMessage response, string key, CancellationToken ct)
        => SafeObject(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key);

    private static JsonElement SafeObject(JsonElement raw, string key) => raw.ValueKind == JsonValueKind.Object
        ? SafeResult(raw, key) : throw new JsonException("Expected an Exa JSON object.");

    private static string? TextValue(JsonElement item) => item.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.String => item.GetString(),
        _ => item.GetRawText()
    };

    private static string Error(JsonElement raw, string fallback) => String(Property(raw, "error"), "message")
        ?? String(raw, "error") ?? String(raw, "message") ?? fallback;

    private static string? StreamDelta(JsonElement raw, bool answer)
    {
        if (answer && TextValue(Property(raw, "answer")) is { Length: > 0 } text) return text;
        foreach (var choice in Array(Property(raw, "choices")))
            if (TextValue(Property(Property(choice, "delta"), "content")) is { Length: > 0 } delta) return delta;
        return TextValue(Property(Property(raw, "output"), "content"));
    }
}
