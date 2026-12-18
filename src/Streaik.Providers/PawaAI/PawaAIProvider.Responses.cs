using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class PawaAIProvider : IResponsesProvider
{
    private static readonly HashSet<string> AgentControls = new(StringComparer.OrdinalIgnoreCase)
        { "name", "description", "intents", "model", "message", "memoryChat", "stream", "input", "tools", "tool_choice" };
    private static readonly HashSet<string> ParserControls = new(StringComparer.OrdinalIgnoreCase)
        { "documents", "model", "input", "stream", "tools", "tool_choice" };

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await foreach (var part in StreamResponseAsync(request, headers, ct))
            if (part is ResponseCompleted done) return done.Response;
        throw new JsonException("Missing PawaAI response.");
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var model = request.Model ?? throw new ProviderRequestException("PawaAI requires a model.");
        if (request.Tools?.Count > 0 || request.PreviousResponseId is not null)
            throw new ProviderRequestException("PawaAI agents and parsers require client-supplied history and do not accept client tools.", 422);
        var wire = new AgentResponses(model, Id);
        var key = ApiKey();
        if (model.StartsWith(AgentPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var result = await RunAgentAsync(request, model[AgentPrefix.Length..], key, headers, ct);
            yield return wire.Created();
            if (result.Text.Length > 0)
                foreach (var evt in wire.Text(result.Text)) yield return evt;
            yield return wire.Finished(new { agent_reference_id = result.Reference, raw = result.Raw });
            yield break;
        }

        if (!IsParser(model)) throw new ProviderRequestException("Select a PawaAI agent or parser model.", 422);
        var parsed = await ParseDocumentsAsync(request, model, key, headers, ct);
        yield return wire.Created();
        foreach (var (item, index) in parsed.Documents.Select((document, index) => (document, index)))
        {
            var filename = String(item, "fileName") ?? parsed.Filenames.ElementAtOrDefault(index);
            var tool = AgentWireMetadata.Activity(Id, $"pawa_document_{Guid.NewGuid():N}", "pawa_document_parse", item, new { filename, model });
            foreach (var evt in wire.Tool(tool)) yield return evt;
            if (String(item, "content") is { Length: > 0 } content)
            {
                var textId = $"msg_{Guid.NewGuid():N}";
                var position = wire.NextIndex;
                foreach (var evt in wire.StartText(textId)) yield return evt;
                yield return wire.TextDelta(position, content, textId);
                foreach (var evt in wire.EndText(position, content, itemId: textId)) yield return evt;
            }
        }
        yield return wire.Finished(new { raw = parsed.Raw, documents = parsed.Documents.Length });
    }

    private async Task<(string Text, string Reference, JsonElement Raw)> RunAgentAsync(ResponseRequest request, string route, string key,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var separator = route.IndexOf('/');
        if (separator <= 0 || separator == route.Length - 1)
            throw new ProviderRequestException("PawaAI agents use agent/{reference}/{language-model}.", 422);
        var reference = route[..separator];
        var messages = (request.Input?.Items ?? []).OfType<ResponseInputMessage>()
            .Select(message => AgentMessage(message.Role.ToString().ToLowerInvariant(), message.Content.Text, message.Content.Parts))
            .Where(message => message.Content.Count > 0).ToList();
        if (messages.Count == 0 && !string.IsNullOrWhiteSpace(request.Input?.Text))
            messages.Add(AgentMessage("user", request.Input.Text, null));
        var latest = messages.FindLastIndex(message => message.Role == "user");
        if (latest < 0) throw new ProviderRequestException("PawaAI agent requests require a user message.", 422);
        var agent = (await ActiveAgentsAsync(key, ct)).FirstOrDefault(row => string.Equals(String(row, "agentReferenceId"), reference, StringComparison.OrdinalIgnoreCase));
        if (agent.ValueKind == JsonValueKind.Undefined) throw new ProviderRequestException("Unknown or inactive PawaAI agent.", 422);

        var options = NativeFields(request.AdditionalProperties, AgentControls);
        Set(options, "name", String(agent, "name") ?? "");
        Set(options, "description", String(agent, "description") ?? "");
        if (!string.IsNullOrWhiteSpace(request.Instructions)) Set(options, "instruction", request.Instructions);
        else options.TryAdd("instruction", JsonSerializer.SerializeToElement(String(agent, "instruction") ?? ""));
        Set(options, "intents", Array(Property(agent, "intents")).ToArray());
        Set(options, "model", route[(separator + 1)..]);
        Set(options, "message", messages[latest]);
        Set(options, "memoryChat", messages.Take(latest));
        Set(options, "stream", false);
        if (request.Temperature is { } temperature) Set(options, "temperature", temperature);
        if (request.TopP is { } topP) Set(options, "top_p", topP);
        if (request.MaxOutputTokens is { } maxTokens) Set(options, "max_tokens", maxTokens);
        options.TryAdd("temperature", JsonSerializer.SerializeToElement(0.1));
        options.TryAdd("top_p", JsonSerializer.SerializeToElement(0.95));
        options.TryAdd("max_tokens", JsonSerializer.SerializeToElement(4096));
        options.TryAdd("frequency_penalty", JsonSerializer.SerializeToElement(0.3));
        options.TryAdd("presence_penalty", JsonSerializer.SerializeToElement(0.3));
        options.TryAdd("seed", JsonSerializer.SerializeToElement(2024));
        if (request.Text is { } settings && Property(JsonSerializer.SerializeToElement(settings, ResponseJson.Default), "format") is
            { ValueKind: JsonValueKind.Object } format) Set(options, "response_format", format);
        using var client = CreateClient();
        var raw = SafeResult(await NativeHttp.PostAsync<object, JsonElement>(client, "agents/chat/request", options, Bearer(key), headers, Json, ct), key);
        var items = Property(Property(raw, "data"), "request");
        if (items.ValueKind != JsonValueKind.Array) throw new JsonException("PawaAI omitted its agent response array.");
        var text = string.Join('\n', Array(items).Select(item => String(Property(item, "message"), "content")).Where(value => !string.IsNullOrEmpty(value)));
        return (text, reference, raw);
    }

    private sealed record PawaMessage(string Role, List<object> Content);

    private static PawaMessage AgentMessage(string role, string? text, IReadOnlyList<ResponseContentPart>? parts)
    {
        List<object> content = [];
        if (!string.IsNullOrEmpty(text)) content.Add(new { type = "text", text });
        foreach (var part in parts ?? [])
            switch (part)
            {
                case InputTextPart input: content.Add(new { type = "text", text = input.Text }); break;
                case OutputTextPart output: content.Add(new { type = "text", text = output.Text }); break;
                case InputImagePart { ImageUrl: { Length: > 0 } url }:
                    content.Add(new { type = "image_url", image_url = new { url } }); break;
                case InputFilePart file when (file.FileData ?? file.FileUrl) is { Length: > 0 } url:
                    content.Add(new { type = "image_url", image_url = new { url } }); break;
                default: throw new ProviderRequestException("Unsupported PawaAI agent message content.", 422);
            }
        return new(role, content);
    }

    private async Task<(JsonElement Raw, JsonElement[] Documents, string[] Filenames)> ParseDocumentsAsync(ResponseRequest request,
        string model, string key, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var latest = request.Input?.Items?.OfType<ResponseInputMessage>().LastOrDefault(message => message.Role == ResponseRole.User);
        var files = (latest?.Content.Parts ?? []).Where(part => part is not InputTextPart).Take(26).ToArray();
        if (files.Length is < 1 or > 25) throw new ProviderRequestException("PawaAI parsing requires 1–25 inline files in the latest user message.", 422);
        var fields = NativeFields(request.AdditionalProperties, ParserControls);
        Set(fields, "model", model);
        var prompt = latest?.Content.Text ?? string.Join('\n', (latest?.Content.Parts ?? []).OfType<InputTextPart>().Select(part => part.Text));
        if (string.IsNullOrWhiteSpace(prompt)) prompt = request.Instructions;
        if (!string.IsNullOrWhiteSpace(prompt)) Set(fields, "prompt", prompt);

        using var form = new MultipartFormDataContent();
        List<string> filenames = [];
        foreach (var part in files)
        {
            var (data, name) = part switch
            {
                InputFilePart { FileId: null, FileUrl: null, FileData: { Length: > 0 } value } file => (value, file.Filename),
                InputImagePart { FileId: null, ImageUrl: { Length: > 0 } value } when value.StartsWith("data:", StringComparison.OrdinalIgnoreCase) => (value, null),
                _ => throw new ProviderRequestException("PawaAI requires inline base64 documents or images.", 422)
            };
            var fileData = data.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? EmbeddedAttachment.FromDataUrl(data, name)
                : EmbeddedAttachment.FromBase64(data, null, name);
            var fileContent = new ByteArrayContent(fileData.Bytes);
            fileContent.Headers.ContentType = new MediaTypeHeaderValue(fileData.MediaType);
            form.Add(fileContent, "documents", fileData.Filename);
            filenames.Add(fileData.Filename);
        }
        AddMultipartFields(form, fields);
        using var client = CreateClient();
        using var response = await SendAsync(client, HttpMethod.Post, "documents/parse", form, "Bearer", key, headers, ct);
        var raw = SafeResult(await response.Content.ReadFromJsonAsync<JsonElement>(Json, ct), key);
        var documents = Property(raw, "data");
        if (documents.ValueKind != JsonValueKind.Array) throw new JsonException("PawaAI omitted its parsed document array.");
        return (raw, Array(documents).ToArray(), filenames.ToArray());
    }

    private static void AddMultipartFields(MultipartFormDataContent form, Dictionary<string, JsonElement> fields)
    {
        foreach (var (name, value) in fields)
            form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);
    }
}
