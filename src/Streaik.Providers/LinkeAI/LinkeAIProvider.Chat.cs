using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.ChatCompletions.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class LinkeAIProvider
{
    private async Task<bool> UseGeminiAsync(ChatCompletionOptions request, CancellationToken ct)
    {
        var entry = await ResolveAsync(request.Model, ct);
        var options = request.AdditionalProperties?.GetValueOrDefault(Id) ?? default;
        var envelope = request.AdditionalProperties?.GetValueOrDefault("providerOptions") ?? default;
        var protocol = String(options, "protocol") ?? String(Property(envelope, Id), "protocol");
        if (protocol == "gemini" || !entry.Chat || entry.GeminiDefault)
            return entry.Gemini ? true : throw Unsupported();
        return false;
    }

    private HttpRequestMessage GeminiRequest(ChatCompletionOptions request, bool stream)
    {
        var payload = GeminiChatWire.Request(request, Id, preserveCallIds: true);
        payload.Remove("protocol");
        if (payload.ContainsKey("attachments")) throw new ProviderRequestException("Use Gemini content parts for attachments.");
        foreach (var content in payload["contents"]!.AsArray())
            foreach (var item in content!["parts"]!.AsArray().OfType<JsonObject>())
            {
                // Change only media parts, never function arguments or schema keys.
                if (item.Remove("inlineData", out var inline) && inline is JsonObject bytes)
                    item["inline_data"] = new JsonObject { ["mime_type"] = bytes["mimeType"]?.DeepClone(), ["data"] = bytes["data"]?.DeepClone() };
                if (item.Remove("fileData", out var file) && file is JsonObject reference)
                {
                    PublicMediaDelivery.RequirePublicHttpsUri((string?)reference["fileUri"]);
                    item["file_data"] = new JsonObject { ["mime_type"] = reference["mimeType"]?.DeepClone(), ["file_uri"] = reference["fileUri"]?.DeepClone() };
                }
            }
        var method = stream ? "streamGenerateContent" : "generateContent";
        return NativeHttp.Post($"/v1beta/models/{Uri.EscapeDataString(request.Model)}:{method}", payload, ChatAuth(),
            MediaJob.EmptyHeaders, Json, stream ? "text/event-stream" : "application/json");
    }

    private JsonObject Map(GeminiChatWire.Turn turn, JsonElement raw, bool stream)
    {
        if (Property(raw, "error") is { ValueKind: JsonValueKind.Object } error)
            throw new UpstreamHttpException(HttpStatusCode.BadGateway,
                ProviderErrorText.Sanitize(String(error, "message"), [ApiKey()]) ?? "LinkeAI generation failed.")
                { NativeCode = Property(error, "code").ToString() };
        var mapped = turn.Chunk(raw, stream);
        mapped["linkeai"] = Copy(NativeMediaOptions.SafeResult(raw, ApiKey()));
        return mapped;
    }

    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!await UseGeminiAsync(request, ct)) return await base.CompleteChatAsync(request, headers, ct);
        using var client = CreateClient();
        using var outbound = GeminiRequest(request, false);
        using var response = await NativeHttp.SendAsync(client, outbound, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var result = Map(new(request.Model), raw, false).Deserialize<ChatCompletion>(Json)!;
        Observe(result, response);
        return result;
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (!await UseGeminiAsync(request, ct))
        {
            await foreach (var part in base.StreamChatAsync(request, headers, ct)) yield return part;
            yield break;
        }
        using var client = CreateClient();
        using var outbound = GeminiRequest(request, true);
        using var response = await NativeHttp.SendAsync(client, outbound, ct);
        var turn = new GeminiChatWire.Turn(request.Model);
        // Gemini ends at EOF and can send usage after the last candidate. Finish verifies candidate completion.
        await foreach (var (_, data) in NativeHttp.ReadNamedSseAsync(response, ct))
        {
            if (data == "[DONE]") break;
            var chunk = Map(turn, JsonSerializer.Deserialize<JsonElement>(data), true).Deserialize<ChatCompletionUpdate>(Json)!;
            Observe(chunk, response);
            yield return chunk;
        }
        var finish = turn.Finish().Deserialize<ChatCompletionUpdate>(Json)!;
        Observe(finish, response);
        yield return finish;
    }
}
