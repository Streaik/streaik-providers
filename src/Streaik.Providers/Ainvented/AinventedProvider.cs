using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Ainvented;

public static class AinventedRegistration
{
    public static IServiceCollection AddAinvented(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, AinventedProvider.Id, "https://ainvented.com/api/v1/");
        return services.AddProvider<AinventedProvider>(AinventedProvider.Id);
    }
}

internal sealed partial class AinventedProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IResponsesProvider
{
    internal const string Id = "ainvented";
    internal const string ReceiptPrefix = "ainvented-operation-";
    private static readonly HashSet<string> ChatModels = new(StringComparer.OrdinalIgnoreCase)
    { "ainvented-default", "ainvented-low", "ainvented-saga", "ainvented-epic", "ainvented-lite", "default", "low", "saga", "epic", "lite" };

    internal static bool IsOperation(string model) => model == "workflow" || model.StartsWith("task/", StringComparison.Ordinal);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        var auth = Bearer(ApiKey());
        var models = await NativeHttp.GetAsync<JsonElement>(client, "models", auth, ct);
        var ids = new HashSet<string>(StringComparer.Ordinal) { "workflow" };
        if (Property(models, "data") is { ValueKind: JsonValueKind.Array } data)
            foreach (var row in data.EnumerateArray())
                if (String(row, "id") is { Length: > 0 } id && !IsOperation(id) && ids.Add(id))
                    yield return new() { Id = id, Name = String(row, "name") ?? id, OwnedBy = String(row, "owned_by") ?? Id,
                        Type = "language", Created = ProviderModelJson.ReadCreated(row) };

        yield return new() { Id = "workflow", Name = "Ainvented workflow", Type = "language", OwnedBy = Id, Tags = ["agent"],
            Description = "Execute the workflow project selected by the API key. Requires a workflow-project key." };

        string? after = null;
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        do
        {
            JsonElement page;
            try { page = await NativeHttp.GetAsync<JsonElement>(client, "tasks?limit=100" + (after is null ? "" : "&after=" + Uri.EscapeDataString(after)), auth, ct); }
            catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound) { yield break; }
            var tasks = Property(page, "data");
            if (tasks.ValueKind != JsonValueKind.Array) tasks = Property(page, "tasks");
            if (tasks.ValueKind != JsonValueKind.Array) yield break;
            foreach (var task in tasks.EnumerateArray())
                if (String(task, "id") is { } id && ValidSegment(id) && Property(task, "enabled").ValueKind != JsonValueKind.False && ids.Add("task/" + id))
                    yield return new() { Id = "task/" + id, Name = String(task, "name") ?? id, OwnedBy = Id, Type = "language", Tags = ["agent"],
                        Description = String(task, "instructions") ?? "Run an Ainvented task." };
            after = String(page, "next_cursor") ?? String(page, "next_after");
            if (after is null && Property(page, "has_more").ValueKind == JsonValueKind.True && tasks.GetArrayLength() > 0)
                after = String(tasks[tasks.GetArrayLength() - 1], "id");
        } while (!string.IsNullOrEmpty(after) && cursors.Count < 100 && cursors.Add(after));
    }

    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = ApiKey();
        using var client = CreateClient();
        var (upstream, responseHeaders) = await NativeHttp.PostJsonAsync(client, ChatEndpointPath, ChatBody(request, false), Bearer(key), headers, Json, ct);
        var raw = NativeMediaOptions.SafeResult(upstream, key);
        var result = raw.Deserialize<ChatCompletion>(Json) ?? throw new JsonException("Ainvented returned an empty chat response.");
        SetMetadata(result.AdditionalProperties ??= [], raw, responseHeaders.GetValueOrDefault("X-Request-Id"));
        return result;
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var key = ApiKey();
        using var client = CreateClient();
        using var message = new HttpRequestMessage(HttpMethod.Post, ChatEndpointPath) { Content = JsonContent.Create(ChatBody(request, true), options: Json) };
        message.Headers.Accept.ParseAdd("text/event-stream");
        NativeHttp.ApplyHeaders(message, headers);
        Bearer(key)(message.Headers);
        using var response = await NativeHttp.SendAsync(client, message, ct);
        var requestId = NativeHttp.SafeResponseMetadataHeaders(response).GetValueOrDefault("X-Request-Id");
        await foreach (var upstream in NativeHttp.ReadSseAsync<JsonElement>(response, Json, _ => false, ct))
        {
            var raw = NativeMediaOptions.SafeResult(upstream, key);
            var update = raw.Deserialize<ChatCompletionUpdate>(Json) ?? throw new JsonException("Invalid Ainvented chat event.");
            SetMetadata(update.AdditionalProperties ??= [], raw, requestId);
            yield return update;
        }
    }

    private static Dictionary<string, JsonElement> ChatBody(ChatCompletionOptions request, bool stream)
    {
        if (!ChatModels.Contains(request.Model)) throw new ProviderRequestException("Unknown Ainvented chat model.");
        var body = NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true);
        body.Remove("store");
        body.Remove("metadata");
        var native = NativeMediaOptions.Read(Id, request.AdditionalProperties, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        // Native tools may be workflow selectors, and [] explicitly disables automatic workflows.
        foreach (var field in new[] { "reasoning_effort", "modalities", "tools", "tool_choice" })
            if (!body.ContainsKey(field) && native.TryGetValue(field, out var value)) body[field] = value;
        if (stream) NativeMediaOptions.Set(body, "stream_options", new { include_usage = true });
        return body;
    }

    private static void SetMetadata(Dictionary<string, JsonElement> extensions, JsonElement raw, string? requestId)
        => extensions["providerMetadata"] = JsonSerializer.SerializeToElement(new Dictionary<string, object>
        {
            [Id] = new { raw, request_id = requestId }
        }, Json);

    private static bool ValidSegment(string id) => id.Length is > 0 and <= 256 && id is not ("." or "..")
        && !id.Any(c => c is '/' or '\\' || char.IsControl(c));
}
