using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.MaritacaAI;

public static class MaritacaAIProviderRegistration
{
    public static IServiceCollection AddMaritacaAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, MaritacaAIProvider.Id, "https://chat.maritaca.ai/api/v1/");
        return services.AddProvider<MaritacaAIProvider>(MaritacaAIProvider.Id);
    }
}

internal sealed class MaritacaAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "maritacaai";
    private static readonly JsonSerializerOptions Wire = ResponseJson.Default;

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.PostAsync<Dictionary<string, JsonElement>, ResponseResult>(client, "responses",
            Payload(request, false), ChatAuth(), headers, Wire, ct);
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        await foreach (var part in NativeHttp.StreamAsync<Dictionary<string, JsonElement>, ResponseStreamPart>(client, "responses",
            Payload(request, true), ChatAuth(), headers, Wire,
            part => part.Type is "response.completed" or "response.failed" or "response.incomplete" or "error", ct)) yield return part;
    }

    // Integrated tools can return generated files only in the completed JSON response.
    internal async IAsyncEnumerable<ResponseStreamPart> StreamChatResponseAsync(ResponseRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (request.Tools?.Any(tool => IntegratedType(tool) is not null) != true)
        {
            await foreach (var part in StreamResponseAsync(request, headers, ct)) yield return part;
            yield break;
        }
        var result = await CreateResponseAsync(request, headers, ct);
        yield return result.Status switch
        {
            "failed" or "cancelled" => new ResponseFailed { Response = result, SequenceNumber = 0 },
            "incomplete" => new ResponseIncompleteEvent { Response = result, SequenceNumber = 0 },
            _ => new ResponseCompleted { Response = result, SequenceNumber = 0 }
        };
    }

    internal static IEnumerable<(string Mime, string Data, string? Name)> GeneratedFiles(ResponseResult response)
    {
        var files = response.AdditionalProperties?.GetValueOrDefault("generated_files") ?? default;
        var seen = new HashSet<(string, string, string?)>();
        foreach (var file in response.OutputItems.Select(item => JsonSerializer.SerializeToElement(item, Wire)).Concat(Array(files)))
        {
            if (String(file, "content_base64") is not { Length: > 0 } data
                || !System.Buffers.Text.Base64.IsValid(data)) continue;
            var mime = String(file, "mime_type");
            if (mime is null || !System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(mime, out var media)) mime = "application/octet-stream";
            else mime = media.MediaType ?? "application/octet-stream";
            var name = String(file, "filename");
            if (seen.Add((mime, data, name))) yield return (mime, data, name);
        }
    }

    private static string? IntegratedType(ResponseToolDefinition tool)
    {
        var name = tool.Type == "function" && tool.Extra?.GetValueOrDefault("name") is { ValueKind: JsonValueKind.String } value
            ? value.GetString() : tool.Type;
        return name?.ToLowerInvariant() switch
        {
            "code_execution" or "code_interpreter" => "code_interpreter",
            "web_search" => "web_search",
            "data_ocean" => "data_ocean",
            _ => null
        };
    }

    private static Dictionary<string, JsonElement> Payload(ResponseRequest request, bool stream)
    {
        var body = NativeOptionsPayload.Build(request, Id, Wire, stream);
        if (request.Tools?.Any(tool => IntegratedType(tool) is not null) == true)
        {
            var tools = request.Tools.Select(tool =>
            {
                var type = IntegratedType(tool);
                if (type is null || type == tool.Type) return tool;
                var extra = tool.Extra is null ? null : new Dictionary<string, JsonElement>(tool.Extra);
                if (tool.Type == "function" && extra is not null)
                    foreach (var key in new[] { "name", "description", "parameters", "strict", "defer_loading" }) extra.Remove(key);
                return new ResponseToolDefinition { Type = type, Extra = extra };
            }).ToList();
            body["tools"] = JsonSerializer.SerializeToElement(tools, Wire);
        }
        if (body.TryGetValue("input", out var input) && input.ValueKind == JsonValueKind.Array && request.Input?.Items is { } items)
        {
            // Sabiá expects plain text on replay of text-only assistant messages. Retain rich and annotated content as-is.
            var converted = input.EnumerateArray().ToArray();
            var index = 0;
            foreach (var item in items)
            {
                if (item is ResponseInputMessage { Role: ResponseRole.Assistant } message && message.Content.Parts is { Count: > 0 } parts
                    && parts.All(part => part is OutputTextPart && JsonSerializer.SerializeToElement(part, Wire)
                        .EnumerateObject().All(property => property.Name is "type" or "text" || property.Value.ValueKind == JsonValueKind.Null
                            || property.Value.ValueKind == JsonValueKind.Array && property.Value.GetArrayLength() == 0)))
                {
                    var fields = converted[index].EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
                    fields["content"] = JsonSerializer.SerializeToElement(string.Concat(parts.Cast<OutputTextPart>().Select(part => part.Text)));
                    converted[index] = JsonSerializer.SerializeToElement(fields);
                }
                index++;
            }
            body["input"] = JsonSerializer.SerializeToElement(converted);
        }
        return body;
    }
}
