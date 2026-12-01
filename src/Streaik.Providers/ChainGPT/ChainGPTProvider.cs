using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.ChainGPT;

public static class ChainGPTProviderRegistration
{
    public static IServiceCollection AddChainGPT(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ChainGPTProvider.Id, "https://api.chaingpt.org/");
        return services.AddProvider<ChainGPTProvider>(ChainGPTProvider.Id);
    }
}

internal sealed class ChainGPTProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IChatCompletionsProvider, INativeChatOptionsProvider, IModelListingProvider
{
    internal const string Id = "chaingpt";
    private static readonly string[] Models = ["general_assistant", "smart_contract_generator"];

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id))) yield break;
        await Task.CompletedTask;
        foreach (var model in Models)
        {
            ct.ThrowIfCancellationRequested();
            yield return new() { Id = model, Name = model, OwnedBy = "ChainGPT", Type = "language" };
        }
    }

    public async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        using var outbound = CreateRequest(request, headers, stream: false);
        using var response = await NativeHttp.SendAsync(client, outbound, ct);
        string text;
        List<JsonElement> events = [];
        if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
        {
            var answer = new System.Text.StringBuilder();
            await foreach (var frame in ReadFramesAsync(response, ct))
            {
                answer.Append(frame.Text);
                if (frame.Raw is { } raw) events.Add(raw);
            }
            text = answer.ToString();
        }
        else
        {
            var frame = Parse(await response.Content.ReadAsStringAsync(ct));
            text = frame.Text ?? "";
            if (frame.Raw is { } raw) events.Add(raw);
        }
        return new() { Id = Guid.NewGuid().ToString("n"), Object = "chat.completion", Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Model = request.Model, Choices = [new() { Index = 0, Message = new() { Role = "assistant", Content = text }, FinishReason = "stop" }],
            AdditionalProperties = events.Count == 0 ? null : Metadata(events.Count == 1 ? events[0] : JsonSerializer.SerializeToElement(events, Json)) };
    }

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        using var outbound = CreateRequest(request, headers, stream: true);
        using var response = await NativeHttp.SendAsync(client, outbound, ct);
        var id = Guid.NewGuid().ToString("n");
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var metadata = new JsonObject();
        yield return Chunk(new() { Role = "assistant" });
        await foreach (var frame in ReadFramesAsync(response, ct))
        {
            if (frame.Raw is { } raw) AccumulateMetadata(metadata, raw);
            if (frame.Text is not null || frame.Raw is not null)
                yield return Chunk(new() { Content = frame.Text }, raw: frame.Raw);
        }
        // Translated protocols have one final metadata envelope, rather than one per upstream frame.
        yield return Chunk(new(), "stop", metadata.Count == 0 ? null : JsonSerializer.SerializeToElement(metadata, Json));

        ChatCompletionUpdate Chunk(ChatCompletionDelta delta, string? finish = null, JsonElement? raw = null)
            => new() { Id = id, Created = created, Model = request.Model,
                Choices = [new() { Index = 0, Delta = delta, FinishReason = finish }], AdditionalProperties = raw is { } value ? Metadata(value) : null };
    }

    private HttpRequestMessage CreateRequest(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, bool stream)
    {
        if (request.Tools?.Any() == true || request.Messages.Any(message => message.Role is "tool" or "function"))
            throw new ProviderRequestException("ChainGPT does not support tool calls.", 422);
        var lines = request.Messages.Select(message => (message.Role, Text: ChatMessageContentExtensions.ToText(message.Content)))
            .Where(message => !string.IsNullOrWhiteSpace(message.Text)).Select(message => $"{message.Role}: {message.Text}");
        var prompt = string.Join("\n\n", lines);
        if (prompt.Length == 0) throw new ProviderRequestException("ChainGPT requires a text prompt.");
        var key = RequiredKey(credentials, Id);
        var options = NativeOptionsPayload.Build(request, Id, Json);
        var body = new Dictionary<string, object?> { ["model"] = request.Model, ["question"] = prompt, ["chatHistory"] = "off" };
        foreach (var field in new[] { "chatHistory", "sdkUniqueId" })
            if (options.TryGetValue(field, out var value))
            {
                if (value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                    throw new ProviderRequestException($"ChainGPT {field} must be a string.");
                if (value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())) body[field] = value;
            }
        var outbound = new HttpRequestMessage(HttpMethod.Post, "chat/stream") { Content = JsonContent.Create(body, options: Json) };
        outbound.Headers.Authorization = new("Bearer", key);
        if (stream) outbound.Headers.Accept.ParseAdd("text/event-stream");
        NativeHttp.ApplyHeaders(outbound, headers);
        return outbound;
    }

    private static async IAsyncEnumerable<(string? Text, JsonElement? Raw)> ReadFramesAsync(HttpResponseMessage response,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (response.Content.Headers.ContentType?.MediaType == "application/json")
        {
            yield return Parse(await response.Content.ReadAsStringAsync(ct));
            yield break;
        }
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(input);
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith(':') || line.StartsWith("event:", StringComparison.Ordinal)
                || line.StartsWith("id:", StringComparison.Ordinal) || line.StartsWith("retry:", StringComparison.Ordinal)) continue;
            var payload = line.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? line[5..].TrimStart(' ') : line;
            if (payload.Trim().Equals("[DONE]", StringComparison.OrdinalIgnoreCase)) yield break;
            if (payload.Length != 0) yield return Parse(payload);
        }
    }

    private static (string? Text, JsonElement? Raw) Parse(string payload)
    {
        JsonElement value;
        try { value = JsonSerializer.Deserialize<JsonElement>(payload, Json); }
        catch (JsonException) { return (payload, null); }
        if (value.ValueKind == JsonValueKind.String) return (value.GetString(), null);
        if (value.ValueKind != JsonValueKind.Object) return (payload, null);
        var error = Property(value, "error");
        if (error.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.False))
            throw new HttpRequestException("ChainGPT returned an error event.");
        var data = Property(value, "data");
        var text = String(data, "bot") ?? String(value, "bot") ?? String(value, "delta") ?? String(value, "text") ?? String(value, "content")
            ?? String(data, "delta") ?? String(data, "text") ?? String(data, "content");
        return (text, value);
    }

    private static void AccumulateMetadata(JsonObject target, JsonElement value)
    {
        foreach (var field in value.EnumerateObject())
        {
            if (field.Name is "bot" or "delta" or "text" or "content" || ProviderErrorText.IsCredentialHeader(field.Name)) continue;
            if (field.NameEquals("data") && field.Value.ValueKind == JsonValueKind.Object)
            {
                var data = target["data"] as JsonObject ?? new();
                AccumulateMetadata(data, field.Value);
                if (data.Count > 0 && data.Parent is null) target["data"] = data;
            }
            else target[field.Name] = Copy(field.Value);
        }
    }

    private static Dictionary<string, JsonElement> Metadata(JsonElement raw)
        => new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(new Dictionary<string, JsonElement> { [Id] = raw }, Json) };
}
