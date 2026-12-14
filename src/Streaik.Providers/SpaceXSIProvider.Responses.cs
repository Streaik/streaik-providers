using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.ChatCompletions.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;

namespace Streaik.Providers;

internal sealed partial class SpaceXSIProvider : IResponsesProvider, INativeChatOptionsProvider
{
    public override IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        // xAI only sends the terminal usage chunk when requested. Respect an explicit opt-out.
        request.StreamOptions ??= new();
        request.StreamOptions.IncludeUsage ??= true;
        return base.StreamChatAsync(request, headers, ct);
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var auth = Bearer(ApiKey());
        using var client = CreateClient();
        request.Store = false;
        var body = NativeOptionsPayload.Build(request, Id, ResponseJson.Default, stream: false);
        return await NativeHttp.PostAsync<Dictionary<string, JsonElement>, ResponseResult>(client,
            CompatiblePath("responses"), body, auth, headers, ResponseJson.Default, ct);
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var auth = Bearer(ApiKey());
        using var client = CreateClient();
        request.Store = false;
        var body = NativeOptionsPayload.Build(request, Id, ResponseJson.Default, stream: true);
        await foreach (var part in NativeHttp.StreamAsync<Dictionary<string, JsonElement>, ResponseStreamPart>(client,
            CompatiblePath("responses"), body, auth, headers, ResponseJson.Default,
            part => part.Type is "response.completed" or "response.incomplete" or "response.failed" or "error", ct))
            yield return part;
    }
}
