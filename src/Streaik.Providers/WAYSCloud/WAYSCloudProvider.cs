using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.WAYSCloud;

public static class WAYSCloudRegistration
{
    public static IServiceCollection AddWAYSCloud(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, WAYSCloudProvider.Id, "https://api.wayscloud.services/v1/");
        PublicMediaDelivery.AddClient(services, WAYSCloudProvider.UploadClient);
        return services.AddProvider<WAYSCloudProvider>(WAYSCloudProvider.Id);
    }
}

internal sealed partial class WAYSCloudProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IResponsesProvider, ITranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "wayscloud", UploadClient = "wayscloud-upload";
    private const string BotPrefix = "chatbot/", TranscriptionModel = "transcription";
    internal const string ReceiptPrefix = "wayscloud-session-", SessionTool = "wayscloud_chatbot_session";
    private static readonly HashSet<string> BotControls = new(StringComparer.OrdinalIgnoreCase) { "model", "bot_id", "message", "stream" };

    internal static bool IsBot([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? model)
        => model?.StartsWith(BotPrefix, StringComparison.OrdinalIgnoreCase) == true;

    protected override Dictionary<string, JsonElement> ChatPayload(ChatCompletionOptions request, bool stream)
    {
        var body = NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true);
        body.Remove("store");
        body.Remove("stream_options");
        return body;
    }

    protected override Dictionary<string, JsonElement> EmbeddingPayload(OpenAIEmbeddingRequest request)
        => NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true);

    protected override JsonElement EmbeddingMetadataBody(JsonElement body) => NativeMediaOptions.SafeResult(body, ApiKey());

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { Length: > 0 } key) yield break;
        await foreach (var model in base.ListModelsAsync(ct)) yield return model;
        yield return new() { Id = TranscriptionModel, Name = "WAYSCloud Transcription", Type = "transcription", OwnedBy = "WAYSCloud" };
        using var client = CreateClient();
        using var message = new HttpRequestMessage(HttpMethod.Get, "chatbot/api/bots");
        NativeHttp.Bearer(key)(message.Headers);
        using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
        // Bot discovery is optional for keys with access only to the model API.
        if (!response.IsSuccessStatusCode) yield break;
        var catalog = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        foreach (var row in Array(Property(catalog, "bots")))
        {
            var bot = String(row, "slug");
            if (string.IsNullOrWhiteSpace(bot)) bot = String(row, "id");
            if (bot is null || !ValidReference(bot) || bot.Contains('/')) continue;
            yield return new() { Id = BotPrefix + bot, Name = String(row, "name") ?? bot,
                Description = String(row, "description"), OwnedBy = "WAYSCloud", Type = "language",
                Tags = String(row, "language") is { Length: > 0 } language ? ["persona", language] : ["persona"] };
        }
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (bot, session, payload) = BotPayload(request);
        var key = ApiKey();
        using var client = CreateClient();
        var raw = await NativeHttp.PostAsync<object, JsonElement>(client, "chatbot/api/chat", payload, NativeHttp.Bearer(key), headers, Json, ct);
        var safe = NativeMediaOptions.SafeResult(raw, key);
        var citations = Property(safe, "citations");
        session = String(safe, "session_id") ?? session;
        var metadata = BotMetadata(bot, session, citations, safe);
        var wire = new AgentResponses(request.Model!, Id);
        var text = String(raw, "response") ?? throw new JsonException("Missing WAYSCloud chatbot response.");
        wire.Add(wire.Message(text, Annotations(citations)));
        if (session is not null) wire.Add(SessionReceipt(bot, session));
        return wire.Complete(metadata, Usage(safe));
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var (bot, session, payload) = BotPayload(request);
        var key = ApiKey();
        using var client = CreateClient();
        using var message = NativeHttp.Post("chatbot/api/chat/stream", payload, NativeHttp.Bearer(key), headers, Json, "text/event-stream");
        using var response = await NativeHttp.SendAsync(client, message, ct);
        var wire = new AgentResponses(request.Model!, Id);
        var text = new StringBuilder();
        var citations = default(JsonElement);
        var frames = new List<object>();
        var length = 0L;
        var complete = false;
        var usage = default(ResponseUsage);
        int? index = null;
        yield return wire.Created();
        await foreach (var (name, data) in NativeHttp.ReadNamedSseAsync(response, ct))
        {
            if (data.Equals("[DONE]", StringComparison.OrdinalIgnoreCase)) { complete = true; break; }
            if ((length += data.Length) > 8_000_000 || frames.Count >= 8192) throw new IOException("WAYSCloud chatbot stream exceeds the size limit.");
            var raw = JsonSerializer.Deserialize<JsonElement>(data, Json);
            if (raw.ValueKind != JsonValueKind.Object) throw new JsonException("Invalid WAYSCloud chatbot event.");
            var safe = NativeMediaOptions.SafeResult(raw, key);
            frames.Add(new { @event = name, data = safe });
            var metadata = Property(safe, "data") is { ValueKind: JsonValueKind.Object } nested ? nested : safe;
            session = String(metadata, "session_id") ?? session;
            if (Property(metadata, "citations") is { ValueKind: JsonValueKind.Array } sources) citations = sources;
            usage = Usage(metadata) ?? usage;
            switch ((String(raw, "type") ?? name)?.ToLowerInvariant())
            {
                case "error":
                    yield return wire.Failed(BotMetadata(bot, session, citations, frames),
                        ProviderErrorText.Sanitize(String(raw, "content"), [key]) ?? "WAYSCloud chatbot failed.");
                    yield break;
                case "token" when String(raw, "content") is { Length: > 0 } delta:
                    if (index is null)
                    {
                        index = wire.NextIndex;
                        foreach (var part in wire.StartText()) yield return part;
                    }
                    text.Append(delta);
                    yield return wire.TextDelta(index.Value, delta);
                    break;
                case "done": complete = true; break;
            }
            if (complete) break;
        }
        if (!complete) throw new IOException("WAYSCloud chatbot ended before completion.");
        if (index is { } slot)
            foreach (var part in wire.EndText(slot, text.ToString(), Annotations(citations))) yield return part;
        if (session is not null)
            foreach (var part in wire.Tool(SessionReceipt(bot, session))) yield return part;
        yield return wire.Finished(BotMetadata(bot, session, citations, frames), usage);
    }

    private static (string Bot, string? Session, Dictionary<string, JsonElement> Payload) BotPayload(ResponseRequest request)
    {
        var bot = IsBot(request.Model) ? request.Model[BotPrefix.Length..] : "";
        if (!ValidReference(bot) || bot.Contains('/')) throw new ProviderRequestException("Select a WAYSCloud chatbot/{bot} model.");
        var payload = AgentWireMetadata.ScopedOptions(request, Id, BotControls);
        if (payload.Keys.Any(name => name != "session_id" && name.Equals("session_id", StringComparison.OrdinalIgnoreCase)))
            throw new ProviderRequestException("Use the exact WAYSCloud field name session_id.");
        var message = AgentResponses.LatestText(request);
        if (string.IsNullOrWhiteSpace(message)) throw new ProviderRequestException("WAYSCloud chatbots require a user message.");
        var receipt = AgentWireMetadata.Receipt(request, Id, SessionTool, ReceiptPrefix, "session_id");
        if (receipt.ValueKind != JsonValueKind.Undefined && String(receipt, "bot_id") != bot)
            throw new ProviderRequestException("WAYSCloud history belongs to a different bot.", 422);
        var legacy = request.Metadata is null ? default : JsonSerializer.SerializeToElement(request.Metadata, Json);
        var explicitSession = String(legacy, "wayscloud.chatbot.session_id") ?? String(legacy, "wayscloud.session_id")
            ?? String(legacy, "session_id") ?? String(legacy, "chatbot.session_id");
        if (payload.TryGetValue("session_id", out var supplied))
            explicitSession = supplied.ValueKind == JsonValueKind.String ? supplied.GetString() : throw new ProviderRequestException("WAYSCloud session_id must be a string.");
        var replay = String(receipt, "session_id");
        if (explicitSession is not null && replay is not null && explicitSession != replay)
            throw new ProviderRequestException("WAYSCloud session_id does not match the history receipt.", 422);
        var session = explicitSession ?? replay;
        if (session is not null)
        {
            if (!ValidReference(session)) throw new ProviderRequestException("Invalid WAYSCloud session ID.");
            NativeMediaOptions.Set(payload, "session_id", session);
        }
        NativeMediaOptions.Set(payload, "bot_id", bot);
        NativeMediaOptions.Set(payload, "message", message);
        return (bot, session, payload);
    }

    private static bool ValidReference(string value) => value.Length is > 0 and <= 512 && value is not ("." or "..")
        && !value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c));
    private static object BotMetadata(string bot, string? session, JsonElement citations, object raw)
        => new { bot_id = bot, session_id = session, citations = citations.ValueKind == JsonValueKind.Array ? citations : (JsonElement?)null, raw };
    private static ResponseMcpCallItem SessionReceipt(string bot, string session)
        => AgentWireMetadata.Activity(Id, ReceiptPrefix + Guid.NewGuid().ToString("N"), SessionTool,
            JsonSerializer.SerializeToElement(new { bot_id = bot, session_id = session }, Json));
    private static object[] Annotations(JsonElement sources) => Array(sources).Select(source => (Source: source, Url: String(source, "url")))
        .Where(item => Uri.TryCreate(item.Url, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0)
        .Select(item => (object)new { type = "url_citation", url = item.Url, title = String(item.Source, "title") ?? item.Url }).ToArray();
    private static ResponseUsage? Usage(JsonElement source)
    {
        var input = ProviderModelJson.ReadInt32(source, "tokens_input");
        var output = ProviderModelJson.ReadInt32(source, "tokens_output");
        return input is >= 0 && output is >= 0 && (long)input.Value + output.Value <= int.MaxValue
            ? new() { InputTokens = input.Value, OutputTokens = output.Value, TotalTokens = input.Value + output.Value } : null;
    }
}
