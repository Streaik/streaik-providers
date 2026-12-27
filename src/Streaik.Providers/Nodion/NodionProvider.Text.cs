using System.Buffers.Text;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.ChatCompletions.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Nodion;

internal sealed partial class NodionProvider
{
    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = ApiKey();
        if (await ResolveKindAsync(request.Model!, ct) != "ocr") return await text.CreateResponseAsync(request, headers, ct);
        var result = await ReadOcrAsync(request.Model!, NativeOptionsPayload.Build(request, Id, ResponseJson.Default,
            mediaOptions: true, legacyMetadata: true), "input", key, headers, ct);
        var writer = new AgentResponses(request.Model!, Id, result.Id, result.Created);
        writer.Add(writer.Message(result.Text));
        return OcrResponse(writer, result);
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var key = ApiKey();
        if (await ResolveKindAsync(request.Model!, ct) != "ocr")
        {
            await foreach (var part in text.StreamResponseAsync(request, headers, ct)) yield return part;
            yield break;
        }
        var result = await ReadOcrAsync(request.Model!, NativeOptionsPayload.Build(request, Id, ResponseJson.Default,
            mediaOptions: true, legacyMetadata: true), "input", key, headers, ct);
        var writer = new AgentResponses(request.Model!, Id, result.Id, result.Created);
        yield return writer.Created();
        foreach (var part in writer.Text(result.Text)) yield return part;
        yield return writer.Finished(OcrResponse(writer, result));
    }

    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = ApiKey();
        if (await ResolveKindAsync(request.Model, ct) != "ocr") return await base.CompleteChatAsync(request, headers, ct);
        return OcrChat(request.Model, await ReadOcrAsync(request.Model, ChatPayload(request, false), "messages", key, headers, ct));
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var key = ApiKey();
        if (await ResolveKindAsync(request.Model, ct) != "ocr")
        {
            await foreach (var part in base.StreamChatAsync(request, headers, ct)) yield return part;
            yield break;
        }
        var result = await ReadOcrAsync(request.Model, ChatPayload(request, true), "messages", key, headers, ct);
        yield return NativeTextTask.Completed(OcrChat(request.Model, result));
    }

    private static ChatCompletion OcrChat(string model, OcrResult result)
        => NativeTextTask.Result(model, Id, result.Text, result.Metadata[Id]);

    private static ResponseResult OcrResponse(AgentResponses writer, OcrResult result)
    {
        var response = writer.Result("completed");
        response.Metadata = result.Metadata.ToDictionary(p => p.Key, p => (object?)p.Value);
        response.Store = false;
        return response;
    }

    private async Task<OcrResult> ReadOcrAsync(string model, Dictionary<string, JsonElement> source, string history, string key,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (Array(source.GetValueOrDefault("tools")).Any()) throw new ProviderRequestException("Nodion OCR does not run conversational tools.", 422);
        var lastUser = Array(source.GetValueOrDefault(history)).LastOrDefault(item => String(item, "role") == "user");
        var documents = Array(Property(lastUser, "content")).Where(part => String(part, "type") is "input_image" or "input_file" or "image_url" or "file")
            .Select(OcrDocument).ToArray();
        if (documents.Length == 0) throw new ProviderRequestException("Attach a PDF, PNG, JPEG, or WebP to the latest user message for Nodion OCR.", 422);

        using var client = CreateClient();
        var text = new List<string>();
        var responses = new List<JsonElement>();
        var responseHeaders = new List<Dictionary<string, string>>();
        var body = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        NativeMediaOptions.Set(body, "model", model);
        foreach (var name in new[] { "pages", "include_image_base64", "include_blocks" })
            if (source.TryGetValue(name, out var value)) body[name] = value;

        foreach (var document in documents)
        {
            NativeMediaOptions.Set(body, "document", document);
            var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "ocr", body, Bearer(key), headers, Json, ct, errorCode: ErrorCode);
            var safe = NativeMediaOptions.SafeResult(raw, key);
            if (Property(safe, "pages") is not { ValueKind: JsonValueKind.Array } pages) throw new JsonException("Missing Nodion OCR pages.");
            text.AddRange(Array(pages).Select(page => String(page, "markdown")).OfType<string>());
            responses.Add(safe);
            responseHeaders.Add(NativeHttp.SafeResponseMetadataHeaderValues(upstream));
        }

        return new($"ocr_{Guid.NewGuid():N}", DateTimeOffset.UtcNow.ToUnixTimeSeconds(), string.Join("\n\n", text),
            new() { [Id] = JsonSerializer.SerializeToElement(new { documents = responses, headers = responseHeaders }, Json) });
    }

    private static Dictionary<string, string> OcrDocument(JsonElement part)
    {
        var type = String(part, "type");
        var url = type switch
        {
            "input_image" => String(part, "image_url"),
            "image_url" => String(Property(part, "image_url"), "url") ?? String(part, "image_url"),
            "input_file" => String(part, "file_data"),
            _ => String(Property(part, "file"), "file_data") ?? String(part, "file_data")
        };
        var comma = url?.IndexOf(',') ?? -1;
        if (comma < 0 || !Base64.IsValid(url.AsSpan(comma + 1), out var length) || length == 0)
            throw new ProviderRequestException("Nodion OCR requires inline base64 PDF, PNG, JPEG, or WebP data; URLs and file IDs are unsupported.", 422);
        var field = url![..comma].ToLowerInvariant() switch
        {
            "data:application/pdf;base64" => "document_url",
            "data:image/png;base64" or "data:image/jpeg;base64" or "data:image/webp;base64" => "image_url",
            _ => throw new ProviderRequestException("Nodion OCR requires inline base64 PDF, PNG, JPEG, or WebP data; URLs and file IDs are unsupported.", 422)
        };
        return new() { ["type"] = field, [field] = url };
    }

    private sealed record OcrResult(string Id, long Created, string Text, Dictionary<string, JsonElement> Metadata);
}
