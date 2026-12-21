using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.Dowse;

public static class DowseRegistration
{
    public static IServiceCollection AddDowse(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, DowseProvider.Id, (_, client) =>
        {
            client.BaseAddress = new Uri("https://api.dowse.dev/v1/");
            client.Timeout = Timeout.InfiniteTimeSpan; // The per-operation deadline also covers response bodies and SSE.
        });
        return services.AddProvider<DowseProvider>(DowseProvider.Id);
    }
}

internal sealed partial class DowseProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "dowse";
    private static readonly HashSet<string> Engines = new(StringComparer.Ordinal)
    {
        "chatgpt", "google", "ai_mode", "bing_ai", "gemini", "naver_ai", "baidu_ai", "ddg_assist", "duck_ai",
        "brave_ai", "reddit_answers", "meta_ai", "bing"
    };

    public bool UsesScopedChatOptions => true;

    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct) => StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct);

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await foreach (var part in RunAsync(request, false, ct))
            if (part is ResponseCompleted { Response: { } result }) return result;
            else if (part is ResponseFailed { Response: { } failed }) return failed;
        throw new IOException("Dowse did not return a terminal result.");
    }

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => RunAsync(request, true, ct);

    internal static bool IsDocumentModel(string? model) => model is "extract" or "parse";

    private async IAsyncEnumerable<ResponseStreamPart> RunAsync(ResponseRequest request, bool streaming, [EnumeratorCancellation] CancellationToken ct)
    {
        var model = request.Model ?? "";
        var segments = model.Split('/');
        var operation = segments[0];
        var variant = segments.Length == 2 ? segments[1] : null;
        string[] fields = operation switch
        {
            "extract" when model == "extract" => ["urls", "extract_depth", "query", "format", "main_content", "max_chars"],
            "parse" when model == "parse" => ["format", "max_chars"],
            "visibility" when variant is not null && Engines.Contains(variant) => ["prompt", "country", "location", "state", "include"],
            "research" when variant is "low" or "medium" or "high" or "deep" => ["query", "output", "urls", "include_domains", "exclude_domains", "output_schema"],
            _ => throw new ProviderRequestException("Unsupported Dowse model.", 422)
        };
        var choice = request.ToolChoice is JsonElement { ValueKind: JsonValueKind.String } value ? value.GetString() : request.ToolChoice as string;
        if (request.Tools?.Any() == true || request.ToolChoice is not null && choice is not ("auto" or "none"))
            throw new ProviderRequestException("Dowse does not accept client tools.", 422);

        var options = Read(Id, request.AdditionalProperties, new HashSet<string>(StringComparer.OrdinalIgnoreCase), legacyMetadata: true);
        var body = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var field in fields)
            if (options.TryGetValue(field, out var option) && option.ValueKind != JsonValueKind.Null) body.Add(field, option);

        var input = LatestTurn(request);
        string[] urls = [];
        EmbeddedAttachment[] files = [];
        switch (operation)
        {
            case "extract":
                urls = ExtractUrls(input, body);
                Set(body, "urls", urls);
                break;
            case "parse":
                files = ParseFiles(input);
                break;
            case "visibility":
                Set(body, "prompt", Prompt(input, body, "prompt"));
                Set(body, "engines", new[] { variant });
                if (body.ContainsKey("location") && body.ContainsKey("state"))
                    throw new ProviderRequestException("Dowse Visibility accepts location or state, not both.", 422);
                break;
            case "research":
                Set(body, "query", Prompt(input, body, "query"));
                Set(body, "level", variant);
                Set(body, "stream", true);
                urls = OptionUrls(body, 10);
                var schema = body.GetValueOrDefault("output_schema");
                if (schema.ValueKind == JsonValueKind.Undefined && request.Text is { } config)
                    schema = Property(Property(JsonSerializer.SerializeToElement(config, ResponseJson.Default), "format"), "schema");
                if (schema.ValueKind != JsonValueKind.Undefined)
                {
                    if (String(schema, "type") != "object" || System.Text.Encoding.UTF8.GetByteCount(schema.GetRawText()) > 16 * 1024)
                        throw new ProviderRequestException("Dowse Research requires an object output schema of at most 16 KB.", 422);
                    body["output_schema"] = schema;
                }
                break;
        }

        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(operation == "research" ? TimeSpan.FromMinutes(12) : TimeSpan.FromMinutes(3));
        var token = deadline.Token;
        var wire = new AgentResponses(model, Id);
        if (streaming) yield return wire.Created();
        if (operation == "research")
        {
            await foreach (var part in ResearchAsync(client, body, key, urls, streaming, wire, token)) yield return part;
            yield break;
        }

        var result = operation switch
        {
            "extract" => ExtractResult(await PostJsonAsync(client, operation, body, key, urls, token)),
            "parse" => await ParseAsync(client, body, files, key, token),
            _ => VisibilityResult(await PostJsonAsync(client, operation, body, key, [], token), variant!)
        };
        foreach (var part in Finish(wire, result, streaming)) yield return part;
    }

    private static async Task<JsonElement> PostJsonAsync(HttpClient client, string path, Dictionary<string, JsonElement> body,
        string key, string[] urls, CancellationToken ct)
    {
        using var request = NativeHttp.Post(path, body, NativeHttp.Bearer(key), NoHeaders, Json, "application/json");
        using var response = await NativeHttp.SendAsync(client, request, ct, ErrorMessage);
        return SafeObject(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key, urls);
    }

    private static readonly IReadOnlyDictionary<string, string> NoHeaders = new Dictionary<string, string>();

    private static JsonElement SafeObject(JsonElement value, string key, string[] urls) => value.ValueKind == JsonValueKind.Object
        ? SafeMediaResult(value, key, urls) : throw new JsonException("Expected a Dowse JSON object.");

    private static string? ErrorMessage(JsonElement value) => String(Property(value, "error"), "message")
        ?? String(value, "error") ?? String(value, "message");

    private static JsonElement[] Items(JsonElement value, string field)
        => Property(value, field) is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray().ToArray() : [];

    private static string? HttpUrl(string? value) => Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme is "https" or "http" && uri.Host.Length > 0 && uri.UserInfo.Length == 0 && uri.IsWellFormedOriginalString() ? value : null;

    private sealed record Turn(string? Text, ResponseContentPart[] Attachments);

    private static Turn LatestTurn(ResponseRequest request)
    {
        var message = request.Input?.Items?.OfType<ResponseInputMessage>().LastOrDefault(item => item.Role == ResponseRole.User);
        if (message is null) return new(request.Input?.Text, []);
        var parts = message.Content.Parts ?? [];
        return new(message.Content.Text ?? string.Join('\n', parts.OfType<InputTextPart>().Select(part => part.Text)),
            parts.Where(part => part is not InputTextPart).ToArray());
    }

    private static string Prompt(Turn input, Dictionary<string, JsonElement> body, string field)
    {
        if (input.Attachments.Length > 0) throw new ProviderRequestException("This Dowse model expects a text prompt, not attachments.", 422);
        var supplied = body.GetValueOrDefault(field);
        var text = string.IsNullOrWhiteSpace(input.Text) && supplied.ValueKind == JsonValueKind.String ? supplied.GetString() : input.Text;
        if (string.IsNullOrWhiteSpace(text) || text.EnumerateRunes().Count() > 2000)
            throw new ProviderRequestException($"Dowse requires a {field} of 1 to 2,000 characters.", 422);
        return text;
    }

    private static string[] OptionUrls(Dictionary<string, JsonElement> body, int limit)
    {
        if (!body.TryGetValue("urls", out var urls)) return [];
        if (urls.ValueKind != JsonValueKind.Array || urls.GetArrayLength() > limit)
            throw new ProviderRequestException($"Dowse accepts up to {limit} URLs in urls.", 422);
        return urls.EnumerateArray().Select(value => value.ValueKind == JsonValueKind.String && HttpUrl(value.GetString()) is { } url ? url
            : throw new ProviderRequestException("Dowse requires HTTP(S) URLs without embedded credentials.", 422)).ToArray();
    }
}
