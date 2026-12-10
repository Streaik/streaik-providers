using System.Net;
using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Catalog;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Vapi;

public static class VapiProviderRegistration
{
    public static IServiceCollection AddVapi(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, VapiProvider.Id, "https://api.vapi.ai/");
        return services.AddProvider<VapiProvider>(VapiProvider.Id);
    }
}

internal sealed class VapiProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "vapi";
    private static readonly Lazy<Dictionary<string, string>> CatalogIdsByName = new(() =>
        (ProviderCatalog.ReadModels(Id)?.Deserialize<ModelResponse>(Json)?.Data ?? [])
            .Where(model => model.Id.StartsWith(Id + "/", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(model.Name))
            .GroupBy(model => model.Name!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().Id[(Id.Length + 1)..], StringComparer.OrdinalIgnoreCase));

    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct)
        => StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct);

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        JsonElement body;
        using (var response = await SendAsync(client, key, request, headers, false, ct))
            body = await NativeHttp.ReadAsync<JsonElement>(response, ResponseJson.Default, ct);
        var cleanupWarning = await DeleteChatAsync(client, key, ChatId(body));
        var result = body.Deserialize<ResponseResult>(ResponseJson.Default) ?? throw new JsonException("Missing Vapi response.");
        if (cleanupWarning is not null)
        {
            var metadata = result.Metadata ??= new(StringComparer.Ordinal);
            var warnings = new List<object?>();
            if (metadata.TryGetValue("warnings", out var existing))
            {
                if (existing is JsonElement { ValueKind: JsonValueKind.Array } array) warnings.AddRange(array.EnumerateArray().Cast<object?>());
                else warnings.Add(existing);
            }
            warnings.Add(new { type = "cleanup_failed", feature = "chat.delete", details = cleanupWarning });
            metadata["warnings"] = warnings;
        }
        return result;
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        string? chatId = null;
        try
        {
            using var response = await SendAsync(client, key, request, headers, true, ct);
            if (response.Content.Headers.ContentType?.MediaType != "text/event-stream") throw new HttpRequestException("Expected a Vapi event stream.");
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            await foreach (var frame in SseParser.Create(stream).EnumerateAsync(ct))
            {
                if (frame.Data.Equals("[DONE]", StringComparison.OrdinalIgnoreCase)) yield break;
                using var document = JsonDocument.Parse(frame.Data);
                var body = document.RootElement;
                if (body.ValueKind != JsonValueKind.Object) continue;
                chatId ??= ChatId(body) ?? ChatId(Property(body, "response"));
                var type = String(body, "type") ?? (frame.EventType == "message" ? null : frame.EventType);
                if (type is null) continue;
                var part = ReadEvent(type, body);
                yield return part;
                if (type is "response.completed" or "response.failed" or "response.incomplete" or "error") yield break;
            }
            throw new IOException("Vapi did not send a terminal event.");
        }
        finally
        {
            await DeleteChatAsync(client, key, chatId);
        }
    }

    private static ResponseStreamPart ReadEvent(string type, JsonElement body)
    {
        // Vapi may supply the type only in the SSE envelope, and nest error fields.
        if (String(body, "type") is not null && (type != "error" || String(body, "message") is not null))
            return body.Deserialize<ResponseStreamPart>(ResponseJson.Default)!;
        var payload = JsonNode.Parse(body.GetRawText())!.AsObject();
        payload["type"] = type;
        if (type == "error" && Property(body, "error") is { ValueKind: JsonValueKind.Object } error)
            foreach (var field in new[] { "message", "param", "code" })
                if (payload[field] is null && String(error, field) is { } value) payload[field] = value;
        return payload.Deserialize<ResponseStreamPart>(ResponseJson.Default)!;
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, string key, ResponseRequest request,
        IReadOnlyDictionary<string, string> headers, bool stream, CancellationToken ct)
    {
        var transcriptFields = request.Input?.Items?.Any(item => item is ResponseInputMessage { Role: ResponseRole.User or ResponseRole.System }) == true
            || !string.IsNullOrEmpty(request.Instructions);
        while (true)
        {
            using var outbound = new HttpRequestMessage(HttpMethod.Post, "chat/responses")
            {
                Content = JsonContent.Create(BuildPayload(request, stream, transcriptFields))
            };
            outbound.Headers.Authorization = new("Bearer", key);
            outbound.Headers.Accept.ParseAdd(stream ? "text/event-stream" : "application/json");
            NativeHttp.ApplyHeaders(outbound, headers);
            var response = await client.SendAsync(outbound, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.IsSuccessStatusCode) return response;
            using (response)
            {
                var diagnostic = await ProviderErrorText.ReadAsync(response, ct, ValidationMessage);
                if (transcriptFields && response.StatusCode is (HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity)
                    && diagnostic is not null && (diagnostic.Contains("message should not exist", StringComparison.OrdinalIgnoreCase)
                        || diagnostic.Contains("input.property message", StringComparison.OrdinalIgnoreCase)))
                {
                    transcriptFields = false;
                    continue;
                }
                if ((int)response.StatusCode >= 400 && ProviderErrorText.Sanitize(diagnostic, [key]) is { } safe)
                    throw new UpstreamHttpException(response.StatusCode, safe);
                response.EnsureSuccessStatusCode();
            }
        }
    }

    private static string? ValidationMessage(JsonElement body)
        => ProviderErrorText.FromJson(body) ?? (Property(body, "message") is { ValueKind: JsonValueKind.Array } list
            ? string.Join("; ", list.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString())) : null);

    private static string? ChatId(JsonElement body)
    {
        var chat = Property(body, "chat");
        var id = String(body, "chat_id") ?? String(body, "chatId") ?? String(chat, "id") ?? String(chat, "chat_id") ?? String(chat, "chatId");
        return id is { Length: > 0 and <= 256 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ? id : null;
    }

    private static async Task<string?> DeleteChatAsync(HttpClient client, string key, string? chatId)
    {
        if (chatId is null) return null;
        // Dispose upstream streaming content first, then bound cleanup independently of the caller's lifetime.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Delete, "chat/" + chatId);
            request.Headers.Authorization = new("Bearer", key);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            return response.IsSuccessStatusCode ? null : $"DELETE /chat/{{id}} returned HTTP {(int)response.StatusCode}.";
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        { return "DELETE /chat/{id} did not complete."; }
    }

    private static readonly HashSet<string> Owned = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "provider", "input", "messages", "instructions", "stream", "store", "background", "conversation", "previous_response_id",
        "assistantId", "assistant_id", "assistantOverrides", "squad", "squadId", "chat", "chatId", "chat_id", "previousChatId", "previous_chat_id", "sessionId", "session_id",
        "headers", "api-key", "api_key", "apiKey", "authorization", "x-api-key", "providerOptions", "providerMetadata", Id
    };

    private static JsonObject BuildPayload(ResponseRequest request, bool stream, bool transcriptFields)
    {
        var payload = new JsonObject();
        var extras = request.AdditionalProperties;
        if (extras?.TryGetValue("providerOptions", out var envelope) == true)
        {
            if (envelope.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("providerOptions must be an object.");
            if (envelope.TryGetProperty(Id, out var options)) Merge(options);
        }
        if (extras?.TryGetValue(Id, out var native) == true) Merge(native);
        foreach (var (name, value) in extras ?? []) AddNativeField(name, value);

        var modelId = request.Model?.Trim();
        if (string.IsNullOrWhiteSpace(modelId)) throw new ProviderRequestException("Vapi requires a model ID.");
        if (!modelId.Contains('/') && CatalogIdsByName.Value.TryGetValue(modelId, out var catalogId)) modelId = catalogId;
        var slash = modelId.IndexOf('/');
        var provider = slash < 0 ? "openai" : modelId[..slash].ToLowerInvariant();
        var model = slash < 0 ? modelId : modelId[(slash + 1)..];
        if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(model)) throw new ProviderRequestException("Invalid Vapi model ID.");
        var assistant = ReadObject(payload["assistant"], "assistant");
        var modelConfig = ReadObject(assistant["model"], "assistant.model");
        var nativeModel = new JsonObject();
        foreach (var (name, value) in modelConfig)
            if (!Owned.Contains(name)) nativeModel[name] = value?.DeepClone();
        nativeModel["provider"] = provider switch { "anthropicbedrock" => "anthropic-bedrock", "customllm" => "custom-llm",
            "inflectionai" => "inflection-ai", "perplexityai" => "perplexity-ai", _ => provider };
        nativeModel["model"] = model;
        var outgoingAssistant = new JsonObject();
        foreach (var (name, value) in assistant)
            if (!Owned.Contains(name)) outgoingAssistant[name] = value?.DeepClone();
        outgoingAssistant["model"] = nativeModel;
        payload["assistant"] = outgoingAssistant;
        payload["input"] = JsonSerializer.SerializeToNode(MapInput(request, transcriptFields), ResponseJson.Default);
        if (request.Temperature is { } temperature) payload["temperature"] = temperature;
        if (request.MaxOutputTokens is { } max) payload["max_output_tokens"] = max;
        if (request.Metadata is { } metadata) payload["metadata"] = JsonSerializer.SerializeToNode(metadata, ResponseJson.Default);
        payload["stream"] = stream;
        return payload;

        void Merge(JsonElement options)
        {
            if (options.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("Vapi options must be an object.");
            foreach (var option in options.EnumerateObject()) AddNativeField(option.Name, option.Value);
        }

        void AddNativeField(string name, JsonElement value)
        {
            if (Owned.Contains(name)) return;
            if (name.Equals("assistant", StringComparison.OrdinalIgnoreCase)) name = "assistant";
            payload[name] = JsonNode.Parse(value.GetRawText());
        }
    }

    private static JsonObject ReadObject(JsonNode? value, string name)
        => value is null ? new() : value as JsonObject ?? throw new ProviderRequestException($"Vapi {name} must be an object.");

    private static object? MapInput(ResponseRequest request, bool transcriptFields)
    {
        var input = request.Input;
        if (string.IsNullOrEmpty(request.Instructions) && (input is null || input.IsText)) return input?.Text;
        var items = new List<object>();
        var time = 0;
        if (!string.IsNullOrEmpty(request.Instructions)) items.Add(Message("system", request.Instructions));
        if (input?.IsText == true) items.Add(Message("user", input.Text ?? ""));
        foreach (var item in input?.Items ?? [])
        {
            if (item is not ResponseInputMessage message) { items.Add(item); continue; }
            var role = message.Role switch { ResponseRole.System => "system", ResponseRole.Assistant => "assistant", ResponseRole.Developer => "developer", _ => "user" };
            var text = message.Content?.Text ?? string.Join('\n', (message.Content?.Parts ?? []).Select(part => part switch
            {
                InputTextPart t => t.Text, OutputTextPart t => t.Text, InputImagePart i => i.ImageUrl, _ => null
            }).Where(chunk => !string.IsNullOrWhiteSpace(chunk)));
            items.Add(Message(role, text));
        }
        return items;

        object Message(string role, string content)
        {
            var start = time++;
            if (transcriptFields && role == "system") return new { role, message = content, time = start, secondsFromStart = start };
            if (transcriptFields && role == "user") return new { role, message = content, time = start, endTime = start, secondsFromStart = start };
            return new { role, content };
        }
    }
}
