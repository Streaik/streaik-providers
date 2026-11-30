using System.Globalization;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class BraveProviderRegistration
{
    public static IServiceCollection AddBrave(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, "brave", "https://api.search.brave.com/res/");
        PublicMediaDelivery.AddClient(services, BraveProvider.Assets);
        return services.AddProvider<BraveProvider>("brave");
    }
}

internal sealed class BraveProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IChatCompletionsProvider, IModelListingProvider, INativeChatOptionsProvider
{
    private const string Id = "brave";
    internal const string Assets = "brave-assets";
    internal const string EventsKey = "brave_events";
    private const string Path = "v1/chat/completions";
    private static readonly string[] Tags = ["citation", "enum_start", "enum_item", "enum_end", "queries", "analyzing",
        "thinking", "blindspots", "progress", "answer", "usage"];

    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct)
        => StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct);

    public async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        return await NativeHttp.PostAsync<Dictionary<string, JsonElement>, ChatCompletion>(client, Path, Payload(request, false), Auth(), headers, Json, ct);
    }

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        var pending = new Dictionary<int, StringBuilder>();
        await foreach (var update in NativeHttp.StreamAsync<Dictionary<string, JsonElement>, ChatCompletionUpdate>(client, Path,
            Payload(request, true), Auth(), headers, Json, _ => false, ct))
        {
            foreach (var choice in update.Choices ?? [])
            {
                if (choice.Delta is not { } delta) continue;
                if (!pending.TryGetValue(choice.Index, out var buffer)) pending.Add(choice.Index, buffer = new());
                buffer.Append(delta.Content);
                if (buffer.Length == 0) continue;
                var text = new StringBuilder();
                var reasoning = new StringBuilder();
                var events = new List<object>();
                var annotations = new List<object>();
                foreach (var (tag, value) in ReadTags(buffer, choice.FinishReason is not null))
                {
                    if (tag is null) { text.Append(value); continue; }
                    var raw = Parse(value);
                    events.Add(new { type = tag, data = raw });
                    if (tag == "answer") text.Append(String(raw, "answer") ?? (raw.ValueKind == JsonValueKind.String ? raw.GetString() : value));
                    else if (tag == "usage") AddCost(update, raw);
                    else if (tag is "citation" or "enum_item" or "thinking")
                    {
                        if (tag == "enum_item") text.Append(String(raw, "original_tokens"));
                        AddCitation(raw);
                        foreach (var source in Array(Property(raw, "citations"))) AddCitation(source);
                        foreach (var url in Array(Property(raw, "urls_selected")).Concat(Array(Property(raw, "urls"))))
                            if (url.ValueKind == JsonValueKind.String) AddCitation(JsonSerializer.SerializeToElement(new { url = url.GetString() }));
                    }
                    if (tag is "thinking" or "queries" or "analyzing" or "blindspots" or "progress")
                        reasoning.AppendLine(String(raw, "query") ?? String(raw, "message") ?? value);
                }
                delta.Content = text.Length == 0 ? null : text.ToString();
                if (events.Count > 0) (delta.AdditionalProperties ??= new())[EventsKey] = JsonSerializer.SerializeToElement(events, Json);
                if (reasoning.Length > 0) (delta.AdditionalProperties ??= new()).TryAdd("reasoning_content", JsonSerializer.SerializeToElement(reasoning.ToString()));
                if (annotations.Count > 0)
                {
                    var fields = delta.AdditionalProperties ??= new();
                    annotations.InsertRange(0, Array(fields.GetValueOrDefault("annotations")).Select(item => (object)item));
                    fields["annotations"] = JsonSerializer.SerializeToElement(annotations, Json);
                }

                void AddCitation(JsonElement raw)
                {
                    var url = String(raw, "url") ?? String(raw, "href");
                    if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")) return;
                    annotations.Add(new { type = "url_citation", url_citation = new { url, title = String(raw, "title") ?? String(raw, "name") ?? url,
                        start_index = Index("start_index"), end_index = Index("end_index") }, brave = raw });
                    int Index(string name) => Property(raw, name) is { ValueKind: JsonValueKind.Number } index && index.TryGetInt32(out var i) ? i : 0;
                }
            }
            yield return update;
        }
    }

    private Action<HttpRequestHeaders> Auth()
    {
        var key = RequiredKey(credentials, Id);
        return headers => headers.Add("x-subscription-token", key);
    }

    private static Dictionary<string, JsonElement> Payload(ChatCompletionOptions request, bool stream)
    {
        var message = request.Messages.LastOrDefault(value => value.Role == "user")
            ?? throw new ProviderRequestException("Brave requires a user message.");
        var body = NativeOptionsPayload.Build(request, Id, Json, stream);
        body["messages"] = JsonSerializer.SerializeToElement(new[] { message }, Json);
        if (request.Store == false) body.Remove("store");
        return body;
    }

    private static IEnumerable<(string? Tag, string Value)> ReadTags(StringBuilder buffer, bool flush)
    {
        while (buffer.Length > 0)
        {
            var value = buffer.ToString();
            var start = value.IndexOf('<');
            if (start != 0)
            {
                var length = start < 0 ? value.Length : start;
                buffer.Remove(0, length);
                yield return (null, value[..length]);
                continue;
            }
            var tag = Tags.FirstOrDefault(name => value.StartsWith($"<{name}>", StringComparison.OrdinalIgnoreCase));
            if (tag is null)
            {
                if (!flush && Tags.Any(name => $"<{name}>".StartsWith(value, StringComparison.OrdinalIgnoreCase))) yield break;
            }
            else
            {
                var offset = tag.Length + 2;
                var end = value.IndexOf($"</{tag}>", offset, StringComparison.OrdinalIgnoreCase);
                if (end >= 0)
                {
                    buffer.Remove(0, end + tag.Length + 3);
                    yield return (tag, value[offset..end]);
                    continue;
                }
                if (!flush && value.Length < 256 * 1024) yield break;
            }
            buffer.Remove(0, 1);
            yield return (null, "<");
        }
    }

    private static JsonElement Parse(string value)
    {
        try { using var document = JsonDocument.Parse(value); return document.RootElement.Clone(); }
        catch (JsonException) { return JsonSerializer.SerializeToElement(value); }
    }

    private static void AddCost(ChatCompletionUpdate update, JsonElement raw)
    {
        if (raw.ValueKind != JsonValueKind.Object) return;
        var total = raw.EnumerateObject().FirstOrDefault(field => field.Name.Equals("X-Request-Total-Cost", StringComparison.OrdinalIgnoreCase)).Value;
        if (total.ValueKind is not (JsonValueKind.Number or JsonValueKind.String)
            || !decimal.TryParse(total.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var cost) || cost < 0) return;
        var fields = update.AdditionalProperties ??= new();
        var metadata = fields.GetValueOrDefault("metadata") is { ValueKind: JsonValueKind.Object } existing ? ToObject(existing) : new JsonObject();
        var gateway = metadata["gateway"] as JsonObject;
        if (gateway is null) metadata["gateway"] = gateway = new();
        if (gateway["cost"] is null) gateway["cost"] = cost;
        fields["metadata"] = JsonSerializer.SerializeToElement(metadata, Json);
    }
}
