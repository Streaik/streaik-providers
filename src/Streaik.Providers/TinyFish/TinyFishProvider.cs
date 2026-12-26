using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.TinyFish;

public static class TinyFishRegistration
{
    public static IServiceCollection AddTinyFish(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, TinyFishProvider.Id, "https://agent.tinyfish.ai/v1/automation/");
        ProviderServiceCollectionExtensions.AddClient(services, TinyFishProvider.FetchClient, "https://api.fetch.tinyfish.ai/");
        services.AddHttpClient(TinyFishProvider.Id, client => client.Timeout = TimeSpan.FromMinutes(10));
        PublicMediaDelivery.AddClient(services, TinyFishProvider.Assets);
        return services.AddProvider<TinyFishProvider>(TinyFishProvider.Id);
    }
}

internal sealed class TinyFishProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IResponsesProvider, IModelListingProvider, INativeChatOptionsProvider
{
    internal const string Id = "tinyfish", FetchClient = "tinyfish-fetch", Assets = "tinyfish-assets";
    internal const string FetchImageTool = "tinyfish_fetch_image";
    private static readonly (string Id, string Name)[] Models =
    [
        ("agent", "Browser Agent"), ("fetch", "Web fetch"), ("research", "Research"), ("research-auto", "Research Auto"),
        ("research-standard", "Research Standard"), ("research-deep", "Research Deep"), ("research-max", "Research Max")
    ];
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "instructions", "messages", "stream", "tools", "tool_choice", "raw", "last_event", "final_result", "stats", "research_run_id" };

    public bool UsesScopedChatOptions => true;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        if (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id))) yield break;
        foreach (var (model, name) in Models)
        {
            ct.ThrowIfCancellationRequested();
            yield return new() { Id = model, Name = name, Type = "language", OwnedBy = "TinyFish", Tags = model == "fetch" ? null : ["agent"] };
        }
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await foreach (var part in RunAsync(request, headers, false, ct))
        {
            if (part is ResponseCompleted completed) return completed.Response;
            if (part is ResponseFailed failed) return failed.Response;
        }
        throw new IOException("TinyFish did not return a terminal response.");
    }

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => RunAsync(request, headers, true, ct);

    private async IAsyncEnumerable<ResponseStreamPart> RunAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        bool stream, [EnumeratorCancellation] CancellationToken ct)
    {
        var model = request.Model?.ToLowerInvariant();
        if (!Models.Any(entry => entry.Id == model)) throw new ProviderRequestException("Select a TinyFish model from discovery.", 422);
        WebTaskInput.RejectTools(request, "TinyFish");
        if (request.PreviousResponseId is not null || request.Conversation is not null || request.Background == true || request.Store == true)
            throw new ProviderRequestException("TinyFish does not use stored Responses. Use native research continuation fields.", 422);

        var fields = NativeMediaOptions.Read(Id, request.AdditionalProperties, Reserved, legacyMetadata: true);
        var messages = (request.Input?.Items ?? []).OfType<ResponseInputMessage>().ToArray();
        var prompt = string.Join("\n\n", new[] { request.Instructions, request.Input?.Text }.Concat(messages.Select(m => WebTaskInput.Text(m)))
            .Where(text => !string.IsNullOrWhiteSpace(text)).Select(text => text!.Trim()));
        var urls = model is "agent" or "fetch" ? Targets(model, fields, messages) : [];
        var key = RequiredKey(credentials, Id);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        var token = deadline.Token;
        using var client = clients.CreateClient(model == "fetch" ? FetchClient : Id);
        var writer = new AgentResponses(model!, Id);
        var path = model switch { "fetch" => "/", "agent" when stream => "run-sse", "agent" => "run", _ => "run-research" };
        var sse = path is "run-sse" or "run-research";
        switch (model)
        {
            case "agent":
                SetPrompt(fields, "goal", prompt);
                NativeMediaOptions.Set(fields, "url", urls[0]);
                if (request.Text is { } config && Property(Property(Element(config), "format"), "schema") is { ValueKind: JsonValueKind.Object } schema)
                    fields.TryAdd("output_schema", schema);
                break;
            case "fetch":
                NativeMediaOptions.Set(fields, "urls", urls);
                fields.TryAdd("format", Element("markdown"));
                fields.TryAdd("image_links", Element(true));
                if (urls.Length > 1 && (Has(fields, "if_none_match") || Has(fields, "if_modified_since")))
                    throw new ProviderRequestException("TinyFish fetch conditional validators require exactly one URL.");
                break;
            default:
                SetPrompt(fields, "query", prompt, 2000);
                if (model!.StartsWith("research-", StringComparison.Ordinal)) NativeMediaOptions.Set(fields, "mode", model[9..]);
                if (Has(fields, "mode") && Value(fields, "mode") is not ("auto" or "standard" or "deep" or "max"))
                    throw new ProviderRequestException("TinyFish research mode must be auto, standard, deep, or max.");
                if (Has(fields, "prior_run_id") && Has(fields, "session_id") || Has(fields, "recency_minutes") && (Has(fields, "after_date") || Has(fields, "before_date")))
                    throw new ProviderRequestException("Conflicting TinyFish research continuation or date options.");
                NativeMediaOptions.Set(fields, "stream", stream);
                break;
        }

        using var message = NativeHttp.Post(path, fields, h => h.Add("X-API-Key", key), headers, Json, sse ? "text/event-stream" : "application/json");
        using var response = await NativeHttp.SendAsync(client, message, token);
        yield return writer.Created();
        if (model == "fetch")
        {
            var raw = Safe(await NativeHttp.ReadAsync<JsonElement>(response, Json, token), key);
            await foreach (var part in FetchOutput(writer, raw, fields["image_links"].ValueKind != JsonValueKind.False, token)) yield return part;
            yield break;
        }
        if (model == "agent" && !stream)
        {
            var raw = Safe(await NativeHttp.ReadAsync<JsonElement>(response, Json, token), key);
            foreach (var part in AgentOutput(writer, raw, urls[0])) yield return part;
            yield break;
        }

        JsonElement final = default, last = default;
        string? researchId = null, sessionId = null, error = null;
        var researchDone = false;
        await foreach (var frame in NativeHttp.ReadSseFramesAsync(response, token))
        {
            if (frame.Data == "[DONE]") break;
            var value = JsonSerializer.Deserialize<JsonElement>(frame.Data);
            if (value.ValueKind != JsonValueKind.Object) throw new JsonException("TinyFish returned an invalid event.");
            var raw = Safe(value, key);
            var name = model == "agent" ? String(raw, "type") ?? frame.Event : String(raw, "event") ?? frame.Event ?? String(raw, "type");
            var type = name?.ToLowerInvariant();
            if (type == "heartbeat") continue;
            if (model == "agent" && type == "complete")
            {
                foreach (var part in AgentOutput(writer, raw, urls[0], frame.Id)) yield return part;
                yield break;
            }
            researchId = String(raw, "research_run_id") ?? researchId;
            sessionId = String(raw, "session_id") ?? sessionId;
            last = raw;
            if (type == "final_result") final = raw;
            if (type is "error" or "failed" || String(raw, "status")?.ToLowerInvariant() is "failed" or "cancelled" or "timed_out")
                error = ProviderErrorText.FromJson(raw) ?? "TinyFish operation failed.";
            if (stream) yield return writer.InProgress(Safe(Element(new { event_name = name, event_id = frame.Id, raw }), key), includeOutput: false);
            if (model == "agent" && error is not null)
            {
                yield return writer.Failed(new { raw }, error);
                yield break;
            }
            if (type == "done") { researchDone = true; break; }
        }
        if (!researchDone || model == "agent") throw new IOException("TinyFish ended its event stream before a terminal event.");
        var report = String(final, "result");
        var metadata = new { research_run_id = researchId, session_id = sessionId, mode = Value(fields, "mode") ?? "deep",
            final_result = Present(final), last_event = Present(last), stats = Present(Property(final, "stats")) };
        if (error is not null) yield return writer.Failed(metadata, error);
        else
        {
            if (report is null) throw new JsonException("TinyFish research completed without a report.");
            var citations = Array(Property(final, "citations")).Select(x => x.ValueKind == JsonValueKind.String ? WebTaskInput.HttpUrl(x.GetString()) : null)
                .OfType<string>().Distinct(StringComparer.Ordinal).Select(url => WebTaskInput.Citation(url, url, 0, report.Length)).ToArray();
            foreach (var part in writer.Text(report, citations)) yield return part;
            yield return writer.Finished(metadata);
        }
    }

    private static IEnumerable<ResponseStreamPart> AgentOutput(AgentResponses writer, JsonElement raw, string url, string? eventId = null)
    {
        var result = Property(raw, "result");
        var metadata = new { run_id = String(raw, "run_id"), target_url = url, event_id = eventId, raw, structured_output = Present(result) };
        if (!string.Equals(String(raw, "status"), "COMPLETED", StringComparison.OrdinalIgnoreCase))
        {
            yield return writer.Failed(metadata, ProviderErrorText.FromJson(raw) ?? "TinyFish browser run failed.");
            yield break;
        }
        var text = Display(result, "No result");
        foreach (var part in writer.Text(text, [WebTaskInput.Citation(url, url, 0, text.Length)])) yield return part;
        yield return writer.Finished(metadata);
    }

    private async IAsyncEnumerable<ResponseStreamPart> FetchOutput(AgentResponses writer, JsonElement raw, bool includeImages, [EnumeratorCancellation] CancellationToken ct)
    {
        var results = Array(Property(raw, "results")).ToArray();
        var errors = Array(Property(raw, "errors")).ToArray();
        if (results.Length == 0 && errors.Length == 0 && Property(raw, "results").ValueKind != JsonValueKind.Array)
            throw new JsonException("TinyFish returned no fetch result list.");
        var metadata = new { raw, result_count = results.Length, error_count = errors.Length };
        foreach (var error in errors)
        {
            var item = AgentWireMetadata.Activity(Id, $"tinyfish-fetch-{writer.NextIndex}", "tinyfish_fetch_error", error, failed: true);
            foreach (var part in writer.Tool(item)) yield return part;
        }
        var images = new HashSet<string>(StringComparer.Ordinal);
        var remaining = 16 * 1024 * 1024;
        using var assets = clients.CreateClient(Assets);
        foreach (var result in results)
        {
            var text = Display(Property(result, "text"), "");
            var url = WebTaskInput.HttpUrl(String(result, "final_url")) ?? WebTaskInput.HttpUrl(String(result, "url"));
            foreach (var part in writer.Text(text, url is null ? [] : [WebTaskInput.Citation(url, String(result, "title") ?? url, 0, text.Length)]))
                yield return part;
            if (!includeImages) continue;
            foreach (var image in Array(Property(result, "image_links")))
            {
                if (image.ValueKind != JsonValueKind.String || image.GetString() is not { } link || remaining <= 0 || images.Count >= 16 || !images.Add(link)) continue;
                var delivered = await InlineImageAsync(assets, link, remaining, ct);
                if (delivered is not { } file) continue;
                remaining -= file.Data.Count;
                var output = AgentWireMetadata.InlineFile(Id, Convert.ToBase64String(file.Data.AsSpan()), file.Mime, Element(new { url = link, source = url }));
                foreach (var part in writer.Tool(AgentWireMetadata.Activity(Id, $"tinyfish-image-{writer.NextIndex}", FetchImageTool, output)))
                    yield return part;
            }
        }
        if (results.Length == 0 && errors.Length > 0) yield return writer.Failed(metadata, "TinyFish could not fetch any requested URL.");
        else yield return writer.Finished(metadata);
    }

    private static async Task<(ArraySegment<byte> Data, string Mime)?> InlineImageAsync(HttpClient client, string link, int remaining, CancellationToken ct)
    {
        try
        {
            var file = await PublicMediaDelivery.DownloadBytesAsync(client, link, "image/png", Math.Min(remaining, 4 * 1024 * 1024), ct);
            return file.Data.Count > 0 && file.Mime is "image/png" or "image/jpeg" or "image/gif" or "image/webp" ? file : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or ProviderRequestException) { return null; }
    }

    private static string[] Targets(string model, Dictionary<string, JsonElement> fields, ResponseInputMessage[] messages)
    {
        var urls = new List<string>();
        foreach (var part in messages.Where(m => m.Role == ResponseRole.User).SelectMany(m => m.Content.Parts ?? []))
        {
            if (part is InputFilePart file) Add(file.FileUrl ?? file.FileData);
            else if (part is InputImagePart image) Add(image.ImageUrl);
            else if (part is not InputTextPart) throw new ProviderRequestException("TinyFish accepts text or HTTP(S) URL inputs.", 422);
        }
        if (model == "agent" && Has(fields, "url")) Add(Value(fields, "url"));
        if (model == "fetch" && fields.TryGetValue("urls", out var list) && list.ValueKind != JsonValueKind.Null)
        {
            if (list.ValueKind != JsonValueKind.Array) throw new ProviderRequestException("TinyFish urls must be an array.");
            foreach (var url in list.EnumerateArray()) Add(url.ValueKind == JsonValueKind.String ? url.GetString() : null);
        }
        var distinct = urls.Distinct(StringComparer.Ordinal).ToArray();
        if (model == "agent" ? distinct.Length != 1 : distinct.Length is < 1 or > 10)
            throw new ProviderRequestException(model == "agent" ? "TinyFish agent requires one URL." : "TinyFish fetch requires one to ten distinct URLs.");
        return distinct;

        void Add(string? url) => urls.Add(WebTaskInput.HttpUrl(url) ?? throw new ProviderRequestException("TinyFish requires absolute HTTP(S) target URLs."));
    }

    private static void SetPrompt(Dictionary<string, JsonElement> fields, string name, string prompt, int limit = int.MaxValue)
    {
        if (prompt.Length == 0) prompt = Value(fields, name) ?? "";
        if (string.IsNullOrWhiteSpace(prompt) || prompt.Length > limit) throw new ProviderRequestException($"Invalid TinyFish {name}.");
        NativeMediaOptions.Set(fields, name, prompt);
    }

    private static bool Has(Dictionary<string, JsonElement> fields, string name) => fields.TryGetValue(name, out var value) && value.ValueKind != JsonValueKind.Null;
    private static string? Value(Dictionary<string, JsonElement> fields, string name) => fields.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static string Display(JsonElement value, string fallback) => value.ValueKind switch
        { JsonValueKind.Undefined or JsonValueKind.Null => fallback, JsonValueKind.String => value.GetString()!, _ => value.GetRawText() };
    private static JsonElement? Present(JsonElement value) => value.ValueKind == JsonValueKind.Undefined ? null : value;
    private static JsonElement Element<T>(T value) => JsonSerializer.SerializeToElement(value, Json);
    private static JsonElement Safe(JsonElement value, string key) => NativeMediaOptions.SafeResult(AgentWireMetadata.Safe(value), key);
}
