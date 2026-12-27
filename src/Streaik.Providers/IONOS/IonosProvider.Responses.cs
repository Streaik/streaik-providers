using System.Text.Json;
using Streaik.Responses;
using Streaik.Responses.Streaming;

namespace Streaik.Providers;

internal sealed partial class IonosProvider
{
    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Model is not { Length: > 0 } model || !SupportsNativeResponses(model))
            throw new ProviderRequestException("IONOS native Responses requires a conversational language model.");
        if (request.Stream == true) throw ResponsesStreamingUnsupported();
        if (request.Store == true || request.Background == true || request.PreviousResponseId is not null || request.Conversation is not null
            || request.Input?.Items?.Any(item => item is ResponseItemReference) == true)
            throw new ProviderRequestException("IONOS Responses requires inline history and does not support store, background, previous_response_id, or conversation.");
        if (request.Tools?.Any(tool => tool.Type != "function") == true)
            throw new ProviderRequestException("IONOS Responses only supports function tools.");
        if (request.ToolChoice is { } choice)
        {
            var wire = JsonSerializer.SerializeToElement(choice, ResponseJson.Default);
            if (wire.ValueKind != JsonValueKind.String || wire.GetString() is not ("auto" or "none"))
                throw new ProviderRequestException("IONOS Responses tool_choice must be auto or none.");
        }

        var body = NativeOptionsPayload.Build(request, Id, ResponseJson.Default, mediaOptions: true, legacyMetadata: true);
        // Even explicitly setting these flags to false is not accepted by IONOS.
        foreach (var field in new[] { "stream", "stream_options", "store", "background", "previous_response_id", "conversation" })
            body.Remove(field);
        using var client = CreateClient();
        return await NativeHttp.PostAsync<Dictionary<string, JsonElement>, ResponseResult>(client, "responses", body,
            Bearer(ApiKey()), headers, ResponseJson.Default, ct);
    }

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw ResponsesStreamingUnsupported();

    private static ProviderRequestException ResponsesStreamingUnsupported() => new("IONOS native Responses does not support stream.");
}
