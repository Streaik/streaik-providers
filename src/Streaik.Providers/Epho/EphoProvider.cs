using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class EphoProviderRegistration
{
    public static IServiceCollection AddEpho(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, EphoProvider.Id, "https://app.epho.io/api/v1/");
        return services.AddProvider<EphoProvider>(EphoProvider.Id);
    }
}

internal sealed class EphoProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IResponsesProvider, IModelListingProvider, INativeChatOptionsProvider
{
    internal const string Id = "epho";
    internal const string ReceiptPrefix = "epho-chat-";
    internal const string SessionTool = "create_epho_chat";
    private const int MaxArtifactBytes = 16 * 1024 * 1024;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct))
        {
            model.Tags = ["agent"];
            yield return model;
        }
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await foreach (var part in StreamResponseAsync(request, headers, ct))
        {
            if (part is ResponseCompleted completed) return completed.Response!;
            if (part is ResponseFailed failed) return failed.Response!;
            if (part is ResponseIncompleteEvent incomplete) return incomplete.Response!;
        }
        throw new IOException("Epho did not finish the turn.");
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var model = request.Model ?? "";
        var split = model.IndexOf('/');
        var harness = split > 0 ? model[..split] : "";
        var nativeModel = split > 0 ? model[(split + 1)..] : "";
        if (harness is not ("codex" or "claude" or "opencode") || string.IsNullOrWhiteSpace(nativeModel)
            || harness == "opencode" && !nativeModel.Contains('/'))
            throw new ProviderRequestException("Use an Epho model of the form epho/{harness}/{model}.");

        var options = AgentResponses.Options(request, Id);
        string? chatId = StringOption(options, "chat_id") ?? StringOption(options, "chatId")
            ?? AgentWireMetadata.Continuation(request, Id, SessionTool, ReceiptPrefix, "chat_id");
        var body = BuildBody(request, options, harness, nativeModel, chatId);
        var wire = new AgentResponses(model, Id);
        var frames = new List<JsonElement>();
        using var client = clients.CreateClient(Id);
        await foreach (var frame in NativeHttp.StreamAsync<Dictionary<string, object?>, JsonElement>(client, "chat", body,
            NativeHttp.Bearer(RequiredKey(credentials, Id)), headers, Json, frame => String(frame, "type") == "done", ct))
        {
            if (frames.Count == 0) yield return wire.Created();
            var raw = AgentWireMetadata.Safe(frame);
            frames.Add(raw);
            switch (String(frame, "type"))
            {
                case "chat":
                    var previous = chatId;
                    chatId = String(frame, "chat_id") ?? previous;
                    if (previous is null && chatId is not null)
                        foreach (var part in wire.Tool(AgentWireMetadata.Activity(Id, ReceiptPrefix + chatId, SessionTool, raw))) yield return part;
                    break;
                case "event":
                    var activity = Property(raw, "event");
                    if (activity.ValueKind != JsonValueKind.Object) activity = raw;
                    var type = String(activity, "type") ?? "event";
                    var tool = String(activity, "tool") ?? String(activity, "tool_name") ?? String(activity, "command");
                    if (tool is null && !type.Contains("tool", StringComparison.OrdinalIgnoreCase) && !type.Contains("command", StringComparison.OrdinalIgnoreCase))
                    {
                        yield return wire.InProgress(new { events = new[] { activity } });
                        break;
                    }
                    var name = tool ?? String(activity, "name") ?? type;
                    var input = Property(activity, "input");
                    foreach (var part in wire.Tool(AgentWireMetadata.Activity(Id, $"epho-event-{frames.Count}", name, activity,
                        input.ValueKind == JsonValueKind.Undefined ? activity : input,
                        failed: String(activity, "status") == "failed" || Property(activity, "is_error").ValueKind == JsonValueKind.True)))
                        yield return part;
                    break;
                case "done":
                    chatId ??= String(frame, "chat_id");
                    if (chatId is null) throw new IOException("Epho did not return a chat ID.");
                    if (String(frame, "output") is { Length: > 0 } text)
                        foreach (var part in wire.Text(text)) yield return part;
                    var files = new List<object>();
                    foreach (var artifact in Array(Property(frame, "artifacts")))
                        files.Add(await FileAsync(client, artifact, ct));
                    var status = String(frame, "status") ?? "completed";
                    var metadata = new { chat_id = chatId, turn_id = String(frame, "turn_id") ?? frames.Select(f => String(f, "turn_id")).LastOrDefault(id => id is not null),
                        harness, model = nativeModel, status, raw, frames, files };
                    if (status is "cancelled" or "canceled" or "incomplete" or "timeout")
                        yield return wire.Incomplete(wire.Result("incomplete", metadata));
                    else if (String(frame, "error") is { Length: > 0 } || status is "failed" or "error")
                        yield return wire.Failed(metadata, "Epho did not complete this turn.");
                    else yield return wire.Finished(metadata);
                    yield break;
                default:
                    yield return wire.InProgress(new { events = new[] { raw } });
                    break;
            }
        }
        throw new IOException("Epho did not send a done event.");
    }

    private static Dictionary<string, object?> BuildBody(ResponseRequest request, Dictionary<string, JsonElement> options,
        string harness, string model, string? chatId)
    {
        var latest = request.Input?.Items?.LastOrDefault() as ResponseInputMessage;
        var parts = latest is { Role: ResponseRole.User } ? latest.Content.Parts ?? [] : [];
        // The agent only accepts its configured tools. Assistant activity is continuation history, not client input.
        var choice = request.ToolChoice is JsonElement { ValueKind: JsonValueKind.String } j ? j.GetString() : request.ToolChoice as string;
        if (request.Tools?.Any() == true || request.ToolChoice is not null && choice is not ("none" or "auto"))
            throw new ProviderRequestException("Epho executes its configured tools, not client tools.", 422);
        if (parts.Any(p => p is not (InputTextPart or InputFilePart or InputImagePart)))
            throw new ProviderRequestException("Epho accepts text and file attachments only.", 422);
        var prompt = latest is { Role: ResponseRole.User } ? latest.Content.Text ?? string.Join('\n', parts.OfType<InputTextPart>().Select(p => p.Text))
            : request.Input?.Text;
        if (string.IsNullOrWhiteSpace(prompt)) throw new ProviderRequestException("Epho requires a non-empty user prompt.");

        var body = new Dictionary<string, object?> { ["prompt"] = prompt };
        if (chatId is null)
        {
            body["harness"] = harness;
            body["model"] = model;
            if (request.Instructions is not null) body["system_prompt"] = request.Instructions;
            if (request.Reasoning?.Effort is { } effort) body["effort"] = effort;
        }
        else body["chat_id"] = chatId;

        foreach (var (name, value) in options)
        {
            if (name.ToLowerInvariant() is "prompt" or "harness" or "model" or "chat_id" or "chatid" or "input_files") continue;
            if (chatId is not null && name.ToLowerInvariant() is ("effort" or "system_prompt" or "mcp_servers" or "instance" or "env" or "labels")) continue;
            body[name] = value;
        }
        var files = options.TryGetValue("input_files", out var configured) ? Array(configured).Cast<object>().ToList() : [];
        foreach (var part in parts)
        {
            if (part is InputFilePart file) files.Add(Attachment(file.Filename, file.FileUrl ?? file.FileData, files.Count));
            else if (part is InputImagePart image) files.Add(Attachment(null, image.ImageUrl, files.Count));
        }
        if (files.Count > 0) body["input_files"] = files;
        return body;
    }

    private static string? StringOption(Dictionary<string, JsonElement> options, string key)
        => options.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text ? text : null;

    private static object Attachment(string? name, string? location, int index)
    {
        name ??= $"input-{index + 1}";
        if (Uri.TryCreate(location, UriKind.Absolute, out var url) && url.Scheme == "https") return new { name, url = location };
        if (string.IsNullOrWhiteSpace(location)) throw new ProviderRequestException("Epho requires file data or an HTTPS file URL.", 422);
        var file = location.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? EmbeddedAttachment.FromDataUrl(location, name)
            : EmbeddedAttachment.FromBase64(location, null, name);
        return new { name = file.Filename, content = Convert.ToBase64String(file.Bytes) };
    }

    private static async Task<object> FileAsync(HttpClient client, JsonElement artifact, CancellationToken ct)
    {
        var name = String(artifact, "name") ?? "artifact";
        var location = String(artifact, "url");
        if (!Uri.TryCreate(client.BaseAddress, location, out var uri) || string.IsNullOrWhiteSpace(location)
            || uri.Scheme != "https" || !string.IsNullOrEmpty(uri.UserInfo))
            throw new IOException("Epho returned an invalid artifact URL.");
        var media = String(artifact, "media_type") ?? "application/octet-stream";
        var raw = AgentWireMetadata.Safe(artifact);
        // External artifact URLs stay client-visible, but are never fetched from the gateway network.
        if (uri.GetLeftPart(UriPartial.Authority) != client.BaseAddress!.GetLeftPart(UriPartial.Authority))
            return new { name, url = uri.AbsoluteUri, media_type = media, raw };

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var response = await NativeHttp.SendAsync(client, request, ct);
        if (response.Content.Headers.ContentLength > MaxArtifactBytes) return new { name, url = uri.AbsoluteUri, media_type = media, raw };
        media = response.Content.Headers.ContentType?.MediaType ?? media;
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        while (await stream.ReadAsync(chunk, ct) is var count && count != 0)
        {
            if (buffer.Length + count > MaxArtifactBytes) return new { name, url = uri.AbsoluteUri, media_type = media, raw };
            buffer.Write(chunk, 0, count);
        }
        var attachment = EmbeddedAttachment.Create(buffer.ToArray(), media, name);
        return new { name = attachment.Filename, url = $"data:{attachment.MediaType};base64,{Convert.ToBase64String(attachment.Bytes)}", media_type = attachment.MediaType, raw };
    }
}
