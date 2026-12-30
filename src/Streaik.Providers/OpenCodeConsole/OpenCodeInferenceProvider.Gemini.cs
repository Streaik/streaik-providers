using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.ChatCompletions.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal abstract partial class OpenCodeInferenceProvider
{
    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!(await RequireModelAsync(request.Model, "language", ct)).Has("generate-content", "google/v1beta"))
            return await base.CompleteChatAsync(request, headers, ct);
        using var client = CreateClient();
        var (raw, _) = await NativeHttp.PostJsonAsync(client, GeminiPath(request.Model, false), GeminiChatWire.Request(request, ProviderId), ChatAuth(), headers, Json, ct);
        var mapper = new GeminiChatWire.Turn(request.Model);
        return mapper.Chunk(raw, false).Deserialize<ChatCompletion>(Json) ?? throw new JsonException("Missing Gemini completion.");
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (!(await RequireModelAsync(request.Model, "language", ct)).Has("generate-content", "google/v1beta"))
        {
            await foreach (var item in base.StreamChatAsync(request, headers, ct)) yield return item;
            yield break;
        }
        using var client = CreateClient();
        using var outbound = new HttpRequestMessage(HttpMethod.Post, GeminiPath(request.Model, true))
            { Content = JsonContent.Create(GeminiChatWire.Request(request, ProviderId), options: Json) };
        ChatAuth()(outbound.Headers);
        outbound.Headers.Accept.ParseAdd("text/event-stream");
        NativeHttp.ApplyHeaders(outbound, headers);
        using var upstream = await NativeHttp.SendAsync(client, outbound, ct);
        var turn = new GeminiChatWire.Turn(request.Model);
        await foreach (var item in ReadOpenCodeEventsAsync(upstream, ct))
            yield return turn.Chunk(item, true).Deserialize<ChatCompletionUpdate>(Json)!;
        yield return turn.Finish().Deserialize<ChatCompletionUpdate>(Json)!;
    }
}
