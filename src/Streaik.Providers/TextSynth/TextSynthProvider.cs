using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.TextSynth;

public static class TextSynthRegistration
{
    public static IServiceCollection AddTextSynth(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, TextSynthProvider.Id, "https://api.textsynth.com/");
        return services.AddProvider<TextSynthProvider>(TextSynthProvider.Id);
    }
}

internal sealed partial class TextSynthProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IChatCompletionsProvider, INativeChatOptionsProvider, IImageModelRoutingProvider, IImageProvider,
      IChatAudioRoutingProvider, ISpeechProvider, ITranscriptionProvider, IEmbeddingMetadataProvider
{
    internal const string Id = "textsynth";
    private const string Translation = "madlad400_7B";
    private static readonly HashSet<string> ChatControls = new(StringComparer.OrdinalIgnoreCase) { "model", "stream", "tools", "tool_choice" };
    private static readonly HashSet<string> EmbeddingControls = new(StringComparer.OrdinalIgnoreCase) { "model", "input", "dimensions", "encoding_format", "user" };

    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct) => StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct);

    public async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Model == Translation) return await TranslateAsync(request, headers, ct);
        var (path, body) = CompletionBody(request, false);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var raw = await NativeHttp.PostAsync<object, JsonElement>(client, path, body, NativeHttp.Bearer(key), headers, Json, ct);
        var result = NativeTextTask.Result(request.Model, Id, "", SafeResult(raw, key));
        result.Usage = Usage(raw);
        result.Choices = Texts(raw).Select((text, index) => new ChatCompletionChoice
        {
            Index = index, FinishReason = Finish(raw, index), Message = new() { Role = "assistant", Content = text }
        }).ToList();
        return result;
    }

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (request.Model == Translation)
        {
            yield return NativeTextTask.Completed(await TranslateAsync(request, headers, ct));
            yield break;
        }
        var (path, body) = CompletionBody(request, true);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var message = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body, options: Json) };
        message.Headers.Authorization = new("Bearer", key);
        NativeHttp.ApplyHeaders(message, headers);
        using var response = await NativeHttp.SendAsync(client, message, ct);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        var id = $"chatcmpl_{Guid.NewGuid():N}";
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var pending = new System.Text.StringBuilder();
        while (true)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line is null && pending.Length == 0) break;
            if (!string.IsNullOrWhiteSpace(line))
            {
                pending.AppendLine(line);
                continue;
            }
            if (pending.Length == 0) continue;
            var raw = JsonSerializer.Deserialize<JsonElement>(pending.ToString(), Json);
            pending.Clear();
            var terminal = Property(raw, "reached_end").ValueKind == JsonValueKind.True;
            yield return new()
            {
                Id = id, Created = created, Model = request.Model, Usage = terminal ? Usage(raw) : null,
                Choices = Texts(raw).Select((text, index) => new ChatCompletionStreamChoice
                { Index = index, Delta = new() { Role = "assistant", Content = text }, FinishReason = terminal ? Finish(raw, index) : null }).ToList(),
                AdditionalProperties = NativeTextTask.Metadata(Id, SafeResult(raw, key))
            };
            if (terminal) yield break;
        }
        throw new IOException("TextSynth ended the completion stream without a terminal frame.");
    }

    private static (string Path, Dictionary<string, JsonElement> Body) CompletionBody(ChatCompletionOptions request, bool stream)
    {
        if (request.Tools?.Any() == true || request.Messages.Any(m => m.Role is not ("user" or "assistant" or "system" or "developer") || m.ToolCalls?.Any() == true))
            throw new ProviderRequestException("TextSynth completions do not accept tool calls.", 422);
        var body = Read(Id, request.AdditionalProperties, ChatControls);
        var turns = request.Messages.Select(m => (m.Role, Text: NativeTextTask.Text(m.Content))).ToArray();
        if (turns.Length == 0) throw new ProviderRequestException("TextSynth requires text input.");
        var dialogue = turns.Where(m => m.Role is "user" or "assistant").ToArray();
        var chat = (request.Model.EndsWith("_instruct", StringComparison.OrdinalIgnoreCase) || request.Model.EndsWith("_it", StringComparison.OrdinalIgnoreCase))
            && dialogue.Length > 0 && dialogue.Select((m, i) => m.Role == (i % 2 == 0 ? "user" : "assistant")).All(valid => valid);
        if (chat)
        {
            Map(body, "messages", dialogue.Select(m => m.Text).ToArray());
            var system = string.Join('\n', turns.Where(m => m.Role is "system" or "developer").Select(m => m.Text));
            if (system.Length != 0) Map(body, "system", system);
        }
        else Map(body, "prompt", turns is [{ Role: "user" }] ? turns[0].Text : string.Join('\n', turns.Select(m => $"{m.Role}: {m.Text}")) + "\nassistant:");
        foreach (var (name, value) in new (string, object?)[] { ("max_tokens", request.MaxCompletionTokens ?? request.MaxTokens),
            ("temperature", request.Temperature), ("top_p", request.TopP), ("stop", request.Stop), ("seed", request.Seed),
            ("n", request.NumberOfChoices), ("presence_penalty", request.PresencePenalty), ("frequency_penalty", request.FrequencyPenalty), ("logit_bias", request.LogitBias) })
            if (value is not null) Map(body, name, value);
        if (request.ResponseFormat is ChatCompletionResponseFormatJsonSchema { JsonSchema.Schema: { } schema }) Map(body, "schema", schema);
        else if (request.ResponseFormat is not (null or ChatCompletionResponseFormatText)) throw new ProviderRequestException("TextSynth supports text or a native JSON schema.", 422);
        Set(body, "stream", stream);
        return (Engine(request.Model, chat ? "chat" : "completions"), body);
    }

    private async Task<ChatCompletion> TranslateAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        NativeTextTask.Validate(request);
        var body = Read(Id, request.AdditionalProperties, ChatControls);
        var texts = request.Messages.Where(m => m.Role == "user").Select(m => NativeTextTask.Text(m.Content)).ToArray();
        if (!body.ContainsKey("text")) Set(body, "text", texts);
        if (body["text"].ValueKind != JsonValueKind.Array || body["text"].GetArrayLength() is < 1 or > 64
            || body["text"].EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String))
            throw new ProviderRequestException("TextSynth translation requires an ordered batch of 1–64 text strings.");
        Map(body, "source_lang", "auto");
        if (!body.TryGetValue("target_lang", out var target) || target.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(target.GetString()))
            throw new ProviderRequestException("TextSynth translation requires the native target_lang option.");
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var raw = await NativeHttp.PostAsync<object, JsonElement>(client, Engine(Translation, "translate"), body, NativeHttp.Bearer(key), headers, Json, ct);
        var translations = Array(Property(raw, "translations")).Select(row => String(row, "text") ?? throw new JsonException("Missing translation text.")).ToArray();
        if (translations.Length != body["text"].GetArrayLength()) throw new JsonException("TextSynth returned an incomplete translation batch.");
        var result = NativeTextTask.Result(request.Model, Id, string.Join('\n', translations), SafeResult(raw, key));
        result.Usage = Usage(raw);
        return result;
    }

    public async Task<OpenAIEmbeddingResponse> EmbedAsync(OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => (await EmbedWithMetadataAsync(request, headers, ct)).Result;

    public async Task<(OpenAIEmbeddingResponse Result, JsonElement Body, Dictionary<string, string?> Headers)> EmbedWithMetadataAsync(
        OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Input.ValueKind != JsonValueKind.String && (request.Input.ValueKind != JsonValueKind.Array
            || request.Input.GetArrayLength() == 0 || request.Input.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String)))
            throw new ProviderRequestException("TextSynth embeddings accept a string or a nonempty string array.");
        if (request.Dimensions is not null || request.EncodingFormat is not (null or "float") || request.User is not null)
            throw new ProviderRequestException("TextSynth embeddings do not support dimensions, non-float encoding, or user.", 422);
        var payload = Read(Id, request.AdditionalProperties, EmbeddingControls);
        Set(payload, "input", request.Input);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var (raw, responseHeaders) = await NativeHttp.PostJsonAsync(client, Engine(request.Model, "embeddings"), payload, NativeHttp.Bearer(key), headers, Json, ct);
        if (Property(raw, "data").ValueKind != JsonValueKind.Array) throw new JsonException("TextSynth response omitted embedding data.");
        var result = raw.Deserialize<OpenAIEmbeddingResponse>(Json)!;
        result.Model = request.Model;
        return (result, SafeResult(raw, key), NativeHttp.SafeResponseMetadataHeaders(responseHeaders));
    }

    private static string Engine(string model, string action)
        => model.Length > 0 && model.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-') && model is not ("." or "..")
            ? $"v1/engines/{model}/{action}" : throw new ProviderRequestException("Invalid TextSynth engine ID.");

    private static void Map(Dictionary<string, JsonElement> body, string field, object value)
        => body.TryAdd(field, JsonSerializer.SerializeToElement(value, Json));

    private static IEnumerable<string> Texts(JsonElement value) => Property(value, "text") switch
    {
        { ValueKind: JsonValueKind.String } text => [text.GetString()!],
        { ValueKind: JsonValueKind.Array } array => array.EnumerateArray().Select(text => text.GetString() ?? ""),
        _ => throw new JsonException("TextSynth response omitted completion text.")
    };

    private static string Finish(JsonElement raw, int index)
    {
        var reason = Property(raw, "finish_reason");
        if (reason.ValueKind == JsonValueKind.Array && index < reason.GetArrayLength()) reason = reason[index];
        return reason.ValueKind == JsonValueKind.String && reason.GetString() == "length" ? "length" : "stop";
    }

    private static int? Count(JsonElement raw, string key)
        => Property(raw, key) is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out var count) && count >= 0 ? count : null;

    private static ChatCompletionUsage? Usage(JsonElement raw)
        => Count(raw, "input_tokens") is { } input && Count(raw, "output_tokens") is { } output
            ? new() { PromptTokens = input, CompletionTokens = output, TotalTokens = checked(input + output) } : null;
}
