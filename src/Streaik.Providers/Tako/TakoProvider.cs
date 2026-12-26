using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.Tako;

public static class TakoRegistration
{
    public static IServiceCollection AddTako(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, TakoProvider.Id, "https://tako.com/api/");
        return services.AddProvider<TakoProvider>(TakoProvider.Id);
    }
}

internal sealed class TakoProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "tako";
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase)
    { "model", "input", "instructions", "stream", "store", "background", "previous_response_id", "conversation", "metadata", "messages", "tools", "tool_choice", "response_format" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct))
            if (model.Id is "search" or "contents" or "answer") yield return model;
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var result = await ExecuteAsync(request, ct);
        var writer = new AgentResponses(request.Model!, Id, String(result.Raw, "request_id"));
        writer.Add(writer.Message(result.Text, result.Citations));
        return writer.Complete(result.Raw, result.Usage);
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await ExecuteAsync(request, ct);
        var writer = new AgentResponses(request.Model!, Id, String(result.Raw, "request_id"));
        yield return writer.Created();
        foreach (var part in writer.Text(result.Text, result.Citations)) yield return part;
        yield return writer.Finished(result.Raw, result.Usage);
    }

    private async Task<(JsonElement Raw, string Text, object[] Citations, ResponseUsage? Usage)> ExecuteAsync(ResponseRequest request, CancellationToken ct)
    {
        var path = request.Model switch
        {
            "search" => "v3/search", "contents" => "v1/contents", "answer" => "v1/answer",
            _ => throw new ProviderRequestException("Select Tako Search, Contents or Answer.", 404)
        };
        WebTaskInput.RejectTools(request, "Tako");
        var options = Read(Id, request.AdditionalProperties, Controls, legacyMetadata: true);
        var user = request.Input?.Items?.OfType<ResponseInputMessage>().LastOrDefault(message => message.Role == ResponseRole.User);
        var text = request.Input?.Text ?? WebTaskInput.Text(user);
        if (user?.Content.Parts?.Any(part => part is not InputTextPart && (request.Model != "contents" || part is not InputFilePart)) == true)
            throw new ProviderRequestException("Tako accepts text or, for Contents, a URL.", 422);

        var quote = false;
        if (request.Model == "contents")
        {
            var optIns = options.Keys.Where(name => name.Equals("variable_cost", StringComparison.OrdinalIgnoreCase)).ToArray();
            var paid = optIns.Length == 1 && optIns[0] == "variable_cost" && options[optIns[0]].ValueKind == JsonValueKind.True;
            foreach (var field in optIns) options.Remove(field); // Local opt-in, not a Tako Contents field.
            var urls = WebTaskInput.FileUrls(user).ToArray();
            var supplied = options.ContainsKey("url") ? StringOption(options, "url")
                : urls.Length == 1 ? urls[0] : urls.Length == 0 ? text.Trim() : null;
            var url = WebTaskInput.HttpUrl(supplied) ?? throw new ProviderRequestException("Tako Contents requires one HTTP(S) URL without credentials.", 422);
            quote = options.GetValueOrDefault("quote_only").ValueKind == JsonValueKind.True;
            var host = new Uri(url).IdnHost.TrimEnd('.');
            if (!quote && !paid && (host.Equals("tako.com", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".tako.com", StringComparison.OrdinalIgnoreCase)))
                throw new ProviderRequestException("Tako card exports require explicit variable-cost opt-in; use quote_only to get the price first.", 422);
            Set(options, "url", url);
            options.TryAdd("mode", JsonSerializer.SerializeToElement("inline"));
        }
        else
        {
            var query = options.ContainsKey("query") ? StringOption(options, "query") : text;
            if (string.IsNullOrWhiteSpace(query)) throw new ProviderRequestException("Tako requires a non-empty query.", 422);
            Set(options, "query", query);
            DefaultVariableCost(options);
            if (request.Model == "answer" && !options.ContainsKey("output_schema") && request.Text is { } format
                && Property(Property(JsonSerializer.SerializeToElement(format, ResponseJson.Default), "format"), "schema") is { ValueKind: JsonValueKind.Object } schema)
                Set(options, "output_schema", schema);
            if (options.GetValueOrDefault("output_schema").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
                && (request.Model != "answer" || StringOption(options, "effort") == "instant"))
                throw new ProviderRequestException("Tako structured output requires Answer with fast or deep effort.", 422);
        }

        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var (body, _) = await NativeHttp.PostJsonAsync(client, path, options, auth => auth.Add("X-API-Key", key),
            new Dictionary<string, string>(), Json, ct, errorText: raw => String(raw, "error_message"), errorCode: raw => String(raw, "error_type"));
        var raw = SafeResult(body, key);
        if (string.IsNullOrWhiteSpace(String(raw, "request_id"))) throw new JsonException("Tako returned no request ID.");
        var results = Array(Property(raw, "cards")).Concat(Array(Property(raw, "web_results"))).Concat(Array(Property(raw, "results"))).ToArray();
        var contents = Array(Property(raw, "contents")).ToArray();
        var output = request.Model switch
        {
            "answer" => String(raw, "answer") ?? throw new JsonException("Tako returned no answer."),
            "contents" => string.Join("\n\n", contents.Select(item => String(item, "data") ?? item.GetRawText())),
            _ => results.Length == 0 ? "No results." : string.Join("\n\n", results.Select(item =>
                $"## {String(item, "title") ?? SourceUrl(item) ?? "Result"}\n\n{String(item, "snippet") ?? String(item, "description")}"))
        };
        var citations = results.Concat(contents).Select(item => (Url: SourceUrl(item), Raw: item)).Where(item => item.Url is not null)
            .DistinctBy(item => item.Url, StringComparer.Ordinal).Select(item => (object)new
            { type = "url_citation", url = item.Url, title = String(item.Raw, "title") ?? item.Url, start_index = 0, end_index = output.Length, raw = item.Raw }).ToArray();
        var usage = !quote && Property(raw, "usage") is { ValueKind: JsonValueKind.Object } meter
            ? meter.Deserialize<ResponseUsage>(ResponseJson.Default) : null;
        return (raw, output, citations, usage);
    }

    private static void DefaultVariableCost(Dictionary<string, JsonElement> options)
    {
        if (!options.TryGetValue("sources", out var sources))
            sources = JsonSerializer.SerializeToElement(new { data = new { }, web = new { } });
        if (sources.ValueKind != JsonValueKind.Object || !sources.EnumerateObject().Any())
            throw new ProviderRequestException("Tako sources must be a non-empty object.", 422);
        var indexes = sources.EnumerateObject().ToDictionary(item => item.Name, item => item.Value, StringComparer.Ordinal);
        if (indexes.ContainsKey("data") && indexes.ContainsKey("tako"))
            throw new ProviderRequestException("Use either Tako's data source or its legacy tako alias, not both.", 422);
        var name = indexes.ContainsKey("data") ? "data" : "tako";
        if (indexes.TryGetValue(name, out var data))
        {
            if (data.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("Tako data source settings must be an object.", 422);
            var settings = data.EnumerateObject().ToDictionary(item => item.Name, item => item.Value, StringComparer.Ordinal);
            if (settings.GetValueOrDefault("variable_cost").ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
                Set(settings, "variable_cost", options.GetValueOrDefault("variable_cost").ValueKind == JsonValueKind.True);
            indexes[name] = JsonSerializer.SerializeToElement(settings);
        }
        Set(options, "sources", indexes);
    }

    private static string? SourceUrl(JsonElement item) => WebTaskInput.HttpUrl(String(item, "webpage_url") ?? String(item, "url") ?? String(item, "source_url"));
}
