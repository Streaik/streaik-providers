using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class FoundenRegistration
{
    public static IServiceCollection AddFounden(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, FoundenProvider.Id, "https://suprsonic.ai/v1/");
        return services.AddProvider<FoundenProvider>(FoundenProvider.Id);
    }
}

internal sealed class FoundenProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "founden", ReceiptTool = "founden_build_execution", ReceiptPrefix = "founden-execution-";
    private const string ModelId = "builds";
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "prompt", "stream", "store", "background", "input", "tools", "tool_choice", "previous_response_id" };
    private static readonly HashSet<string> ResponseHeaders = new(StringComparer.OrdinalIgnoreCase)
        { "X-Credits-Used", "X-RateLimit-Remaining", "X-RateLimit-Limit", "X-RateLimit-Reset", "Retry-After" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        ct.ThrowIfCancellationRequested();
        if (!string.IsNullOrWhiteSpace(credentials.GetApiKey(Id)))
            yield return new() { Id = ModelId, Name = "Founden Builds", OwnedBy = "Founden", Type = "language", Tags = ["agent"],
                Description = "Start, iterate, check or stop a Founden cloud build via Suprsonic." };
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var turn = await SendAsync(request, headers, ct);
        var response = new AgentResponses(ModelId, Id);
        response.Add(turn.Receipt);
        for (var index = 0; index < turn.Text.Length; index++)
            response.Add(response.Message(turn.Text[index], itemId: turn.Receipt.Id + "_text_" + index));
        return response.Complete(turn.Metadata);
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        // The build API returns JSON. Frame its completed operation, without opening the undocumented stream_url.
        var turn = await SendAsync(request, headers, ct);
        var response = new AgentResponses(ModelId, Id);
        yield return response.Created();
        var toolIndex = response.NextIndex;
        yield return response.StartTool(turn.Receipt);
        yield return response.EndTool(toolIndex, turn.Receipt);
        for (var index = 0; index < turn.Text.Length; index++)
        {
            var itemId = turn.Receipt.Id + "_text_" + index;
            var outputIndex = response.NextIndex;
            foreach (var part in response.StartText(itemId)) yield return part;
            yield return response.TextDelta(outputIndex, turn.Text[index], itemId);
            foreach (var part in response.EndText(outputIndex, turn.Text[index], itemId: itemId)) yield return part;
        }
        yield return response.Finished(turn.Metadata);
    }

    private async Task<Turn> SendAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Model != ModelId) throw new ProviderRequestException("Select founden/builds.", 422);
        if (request.Background == true || request.Store == true || request.PreviousResponseId is not null)
            throw new ProviderRequestException("Continue a Founden build with its execution_id or execution receipt.", 422);
        var toolChoice = request.ToolChoice is JsonElement { ValueKind: JsonValueKind.String } choice ? choice.GetString() : request.ToolChoice as string;
        if (request.Tools?.Any() == true || request.ToolChoice is not null && toolChoice is not ("auto" or "none"))
            throw new ProviderRequestException("Founden builds do not accept client tools.", 422);

        var native = NativeMediaOptions.Read(Id, request.AdditionalProperties, Controls);
        var explicitId = TakeString("execution_id");
        var action = TakeString("action");
        var company = TakeString("company_id");
        // The metadata envelope is for replay only; only request options choose an operation or populate its body.
        var replay = Property(request.AdditionalProperties?.GetValueOrDefault("providerMetadata") ?? default, Id);
        var execution = explicitId ?? String(replay, "execution_id") ?? FindExecution(request);
        if (execution is not null && !ValidExecution(execution)) throw new ProviderRequestException("Invalid Founden execution_id.");
        action ??= execution is null ? "start" : "message";
        if (action is not ("start" or "message" or "status" or "stop"))
            throw new ProviderRequestException("Founden action must be start, message, status or stop.");
        if (action == "start" ? execution is not null : execution is null)
            throw new ProviderRequestException(action == "start" ? "Founden start cannot target an existing build." : $"Founden {action} requires an execution_id.");
        if (company is not null && action != "start") throw new ProviderRequestException("Founden company_id is only valid on start.");
        var hasBody = action is "start" or "message";
        if (hasBody)
        {
            var prompt = LatestText(request);
            if (string.IsNullOrWhiteSpace(prompt)) throw new ProviderRequestException($"Founden {action} requires a user prompt.");
            NativeMediaOptions.Set(native, "prompt", prompt);
            if (company is not null) NativeMediaOptions.Set(native, "company_id", company);
        }
        else if (native.Count > 0) throw new ProviderRequestException($"Founden {action} does not accept a request body.");

        var path = action == "start" ? "builds" : "builds/" + Uri.EscapeDataString(execution!);
        if (action is "message" or "stop") path += "/" + action;
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var outbound = new HttpRequestMessage(action == "status" ? HttpMethod.Get : HttpMethod.Post, path);
        outbound.Headers.Authorization = new("Bearer", key);
        outbound.Headers.Accept.ParseAdd("application/json");
        NativeHttp.ApplyHeaders(outbound, headers);
        if (hasBody) outbound.Content = System.Net.Http.Json.JsonContent.Create(native, options: Json);
        using var upstream = await NativeHttp.SendAsync(client, outbound, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        if (Property(raw, "success").ValueKind != JsonValueKind.True) throw new JsonException("Founden did not accept the build operation.");
        var safe = NativeMediaOptions.SafeResult(raw, key);
        var data = Property(safe, "data");
        var resolved = String(data, "execution_id") ?? execution;
        if (!ValidExecution(resolved) || execution is not null && resolved != execution)
            throw new JsonException("Founden returned an invalid or mismatched execution_id.");
        var metadata = new Dictionary<string, object?> { ["execution_id"] = resolved, ["action"] = action, ["raw"] = safe,
            ["headers"] = upstream.Headers.Where(header => ResponseHeaders.Contains(header.Key))
                .ToDictionary(header => header.Key, header => string.Join(',', header.Value).Replace(key, "[redacted]", StringComparison.Ordinal)) };
        foreach (var field in new[] { "data", "metadata", "credits_used" })
            if (Property(safe, field) is { ValueKind: not JsonValueKind.Undefined } value) metadata[field] = value;
        foreach (var field in new[] { "company_id", "status", "stream_url", "preview_url" })
            if (Property(data, field) is { ValueKind: not JsonValueKind.Undefined } value) metadata[field] = value;
        var receipt = new ResponseMcpCallItem { Id = ReceiptPrefix + Guid.NewGuid().ToString("N"), Name = ReceiptTool, ServerLabel = Id,
            Status = "completed", Arguments = JsonSerializer.Serialize(new { action, execution_id = resolved }, Json),
            Output = JsonSerializer.SerializeToElement(new { execution_id = resolved, raw = safe }, Json) };
        return new(receipt, new[] { String(data, "message"), String(data, "preview_url") }.OfType<string>().Where(text => text.Length > 0).ToArray(), metadata);

        string? TakeString(string field)
        {
            if (!native.Remove(field, out var value)) return null;
            if (value.ValueKind != JsonValueKind.String || value.GetString() is not { } text || string.IsNullOrWhiteSpace(text))
                throw new ProviderRequestException($"Founden {field} must be a nonempty string.");
            return text;
        }
    }

    private static bool ValidExecution(string? value) => value is { Length: > 0 and <= 256 } && value is not ("." or "..")
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private static string? LatestText(ResponseRequest request)
    {
        if (request.Input?.Items is not { Count: > 0 } items) return request.Input?.Text;
        if (items.LastOrDefault() is not ResponseInputMessage { Role: ResponseRole.User } user) return null;
        return user.Content.Text ?? string.Join('\n', (user.Content.Parts ?? [])
            .Select(part => part is InputTextPart text ? text.Text : throw new ProviderRequestException("Founden accepts only text prompts.", 422)));
    }

    private static string? FindExecution(ResponseRequest request)
    {
        foreach (var item in request.Input?.Items?.Reverse() ?? [])
        {
            var output = item switch
            {
                ResponseMcpCallItem { ServerLabel: Id, Name: ReceiptTool, Error: null, Output: { } value } => value,
                ResponseFunctionCallOutputItem { CallId: { } call, Output: { } value } when call.StartsWith(ReceiptPrefix, StringComparison.Ordinal)
                    => JsonSerializer.SerializeToElement(value, Json),
                _ => default
            };
            if (output.ValueKind == JsonValueKind.String)
            {
                try { output = JsonSerializer.Deserialize<JsonElement>(output.GetString()!, Json); }
                catch (JsonException) { continue; }
            }
            if ((String(output, "execution_id") ?? String(Property(output, "structuredContent"), "execution_id")) is { } execution)
                return execution;
        }
        return null;
    }

    private sealed record Turn(ResponseMcpCallItem Receipt, string[] Text, Dictionary<string, object?> Metadata);
}
