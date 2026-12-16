using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Nolgia;

public static class NolgiaRegistration
{
    public static IServiceCollection AddNolgia(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, NolgiaProvider.Id, "https://api.nolgia.ai/v1/");
        return services.AddProvider<NolgiaProvider>(NolgiaProvider.Id);
    }
}

internal sealed class NolgiaProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "nolgia";
    internal const string SessionTool = "nolgia_session";
    internal const string ReceiptPrefix = "nolgia_";
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase) { "model", "stream" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await Task.CompletedTask;
        yield return new() { Id = "agent", Name = "NOLGIA Agent", OwnedBy = "NOLGIA", Type = "language", Tags = ["agent"] };
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await foreach (var frame in StreamResponseAsync(request, headers, ct))
            if ((frame switch { ResponseCompleted completed => completed.Response, ResponseFailed failed => failed.Response,
                ResponseIncompleteEvent incomplete => incomplete.Response, _ => null }) is { } result) return result;
        throw new JsonException("NOLGIA turn ended without a result.");
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (request.Model is not "agent") throw new ProviderRequestException("Select nolgia/agent.");
        if (request.Background == true || request.Store == true || request.PreviousResponseId is not null)
            throw new ProviderRequestException("Use NOLGIA session receipts or session_id for continuation.", 422);
        var text = AgentResponses.LatestText(request);
        if (request.Input?.Items?.OfType<ResponseInputMessage>().Where(item => item.Role == ResponseRole.User)
            .SelectMany(item => item.Content.Parts ?? []).Any(part => part is not InputTextPart) == true)
            throw new ProviderRequestException("NOLGIA accepts text turns; pass asset references in native provider options.", 422);

        var body = NativeMediaOptions.Read(Id, request.AdditionalProperties?.Where(entry => entry.Key is Id or "providerOptions").ToDictionary(), Controls);
        if (body.Remove("body", out var nativeBody))
        {
            if (nativeBody.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("NOLGIA body must be an object.");
            foreach (var (name, value) in NativeMediaOptions.ReadFlat(Id, nativeBody.EnumerateObject().ToDictionary(entry => entry.Name, entry => entry.Value), Controls))
                body[name] = value;
        }
        var timeoutMs = TakeInteger(body, "timeoutMs", 600_000, 1, 3_600_000);
        var interval = TakeInteger(body, "pollIntervalMs", 1000, 1, 10_000);
        var maxInterval = TakeInteger(body, "maxPollIntervalMs", 10_000, interval, 10_000);
        var session = Session(JsonSerializer.SerializeToElement(body, Json), allowAlias: true);
        body.Remove("sessionId");
        var replay = Session(Property(request.AdditionalProperties?.GetValueOrDefault("providerMetadata") ?? default, Id), allowAlias: true);
        var receipt = PreviousSession(request);
        if (new[] { session, replay, receipt }.OfType<string>().Distinct(StringComparer.Ordinal).Skip(1).Any())
            throw new ProviderRequestException("Conflicting NOLGIA session IDs.");
        session ??= replay ?? receipt;
        if (body.TryGetValue("new_session", out var start) && (start.ValueKind != JsonValueKind.Object || session is not null))
            throw new ProviderRequestException("new_session must be an object and cannot continue an existing session.");
        if (session is null && request.Input?.Items?.OfType<ResponseInputMessage>().Any(item => item.Role == ResponseRole.Assistant) == true)
            throw new ProviderRequestException("NOLGIA history requires a receipt or session_id.");
        if (body.TryGetValue("content", out var content)) text = content.ValueKind == JsonValueKind.String ? content.GetString() : null;
        if (string.IsNullOrWhiteSpace(text)) throw new ProviderRequestException("NOLGIA requires a nonempty user message.");
        NativeMediaOptions.Set(body, "content", text);
        if (session is not null) NativeMediaOptions.Set(body, "session_id", session);
        else if (!body.ContainsKey("new_session")) NativeMediaOptions.Set(body, "new_session", new { });

        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(timeoutMs);
        var token = timeout.Token;
        var auth = NativeHttp.Bearer(key);
        var (accepted, _) = await NativeHttp.PostJsonAsync(client, "agent/messages", body, auth, headers, Json, token);
        var returned = String(accepted, "session_id");
        if (session is not null && returned is not null && session != returned)
            throw new JsonException("NOLGIA returned a different session ID.");
        session ??= returned;
        if (!NativeVideoMedia.ValidId(session)) throw new JsonException("NOLGIA returned no valid session ID.");
        var message = String(accepted, "agent_message_id");
        if (!NativeVideoMedia.ValidId(message) && !(message is null && body.GetValueOrDefault("steering").ValueKind == JsonValueKind.True
            && !string.IsNullOrWhiteSpace(String(accepted, "user_message_id"))))
            throw new JsonException("NOLGIA returned no valid agent message ID.");

        var wire = new AgentResponses(request.Model, Id);
        var receiptId = ReceiptPrefix + Guid.NewGuid().ToString("N");
        var metadata = new Dictionary<string, JsonElement>
        {
            ["session_id"] = JsonSerializer.SerializeToElement(session), ["agent_message_id"] = JsonSerializer.SerializeToElement(message),
            ["submit"] = Safe(accepted)
        };
        yield return wire.Created();
        yield return wire.InProgress(metadata);
        string? status = null;
        string? output = null;
        if (message is not null)
        {
            while (true)
            {
                var reply = await NativeHttp.GetAsync<JsonElement>(client, $"agent/messages/{Uri.EscapeDataString(message)}", auth, token);
                status = String(reply, "status");
                if (status is not ("pending" or "complete" or "failed" or "interrupted"))
                    throw new JsonException("NOLGIA returned an unknown message status.");
                metadata["message"] = Safe(reply);
                yield return wire.InProgress(metadata);
                if (status != "pending")
                {
                    output = String(metadata["message"], status == "complete" ? "content" : "error");
                    break;
                }
                await Task.Delay(interval, token);
                interval = Math.Min(maxInterval, (int)Math.Ceiling(interval * 1.5));
            }
            metadata["assets"] = Safe(await NativeHttp.GetAsync<JsonElement>(client, $"agent/sessions/{Uri.EscapeDataString(session!)}/assets", auth, token));
        }

        var raw = JsonSerializer.SerializeToElement(metadata, Json);
        var activity = new ResponseMcpCallItem { Id = receiptId, Name = SessionTool, ServerLabel = Id, Status = "completed", Arguments = raw.GetRawText(), Output = raw };
        foreach (var frame in wire.Tool(activity)) yield return frame;
        if (!string.IsNullOrEmpty(output))
            foreach (var frame in wire.Text(output)) yield return frame;
        yield return status switch
        {
            "complete" => wire.Finished(raw),
            "failed" => wire.Failed(raw, output ?? "NOLGIA turn failed."),
            _ => wire.Incomplete(wire.Result("incomplete", raw))
        };

        JsonElement Safe(JsonElement value) => NativeMediaOptions.SafeResult(value, key);
    }

    private static string? PreviousSession(ResponseRequest request)
    {
        foreach (var item in request.Input?.Items?.Reverse() ?? [])
        {
            var raw = item switch
            {
                ResponseMcpCallItem call when call.Name == SessionTool && call.ServerLabel == Id && call.Id?.StartsWith(ReceiptPrefix, StringComparison.Ordinal) == true
                    => call.Output is JsonElement { ValueKind: JsonValueKind.Object } obj ? obj.GetRawText()
                        : call.Output is JsonElement { ValueKind: JsonValueKind.String } str ? str.GetString() : call.Arguments,
                ResponseFunctionCallOutputItem result when result.CallId?.StartsWith(ReceiptPrefix, StringComparison.Ordinal) == true => result.Output,
                _ => null
            };
            if (raw is null) continue;
            try
            {
                using var document = JsonDocument.Parse(raw);
                if (Session(document.RootElement, allowAlias: false) is { } session) return session;
            }
            catch (JsonException) { throw new ProviderRequestException("Invalid NOLGIA session receipt."); }
        }
        return null;
    }

    private static string? Session(JsonElement options, bool allowAlias)
    {
        var snake = Read("session_id");
        var camel = allowAlias ? Read("sessionId") : null;
        if (snake is not null && camel is not null && snake != camel) throw new ProviderRequestException("Conflicting NOLGIA session IDs.");
        return snake ?? camel;

        string? Read(string name)
        {
            var value = Property(options, name);
            if (value.ValueKind == JsonValueKind.Undefined) return null;
            if (value.ValueKind != JsonValueKind.String || !NativeVideoMedia.ValidId(value.GetString()))
                throw new ProviderRequestException($"NOLGIA {name} must be a valid session ID.");
            return value.GetString();
        }
    }

    private static int TakeInteger(Dictionary<string, JsonElement> body, string name, int fallback, int min, int max)
        => !body.Remove(name, out var value) ? fallback : value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            && number >= min && number <= max ? number : throw new ProviderRequestException($"NOLGIA {name} must be between {min} and {max}.");
}
