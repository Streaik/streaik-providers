using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.ScrapeLLM;

public static class ScrapeLLMRegistration
{
    public static IServiceCollection AddScrapeLLM(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ScrapeLLMProvider.Id, (_, client) =>
        {
            client.BaseAddress = new Uri("https://api.scrapellm.com/");
            client.Timeout = TimeSpan.FromSeconds(310);
        });
        return services.AddProvider<ScrapeLLMProvider>(ScrapeLLMProvider.Id);
    }
}

internal sealed class ScrapeLLMProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "scrapellm";
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase)
        { "prompt", "model", "scraper", "stream", "store", "background", "input", "messages", "tools", "tool_choice" };
    private static readonly string[] SourceFields = ["links", "sources", "citations", "web_sources", "search_results", "products"];
    private static readonly JsonSerializerOptions Pretty = new(Json) { WriteIndented = true };

    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct)
        => StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct);

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (text, citations, metadata) = await ScrapeAsync(request, ct);
        var wire = new AgentResponses(request.Model!, Id);
        wire.Add(wire.Message(text, citations));
        return wire.Complete(metadata);
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var (text, citations, metadata) = await ScrapeAsync(request, ct);
        var wire = new AgentResponses(request.Model!, Id);
        yield return wire.Created();
        foreach (var part in wire.Text(text, citations)) yield return part;
        yield return wire.Finished(metadata);
    }

    private async Task<(string Text, object[] Citations, object Metadata)> ScrapeAsync(ResponseRequest request, CancellationToken ct)
    {
        WebTaskInput.RejectTools(request, "ScrapeLLM");
        var scraper = request.Model?.ToLowerInvariant() switch
        {
            "google-ai-mode" or "google_ai_mode" => "google_ai_mode",
            "amazon-rufus" or "amazon_rufus" => "amazon_rufus",
            "chatgpt" or "perplexity" or "grok" or "gemini" or "copilot" => request.Model.ToLowerInvariant(),
            _ => throw new ProviderRequestException("Select a supported ScrapeLLM model.", 422)
        };
        var prompt = request.Input?.Text;
        if (prompt is null)
            foreach (var message in (request.Input?.Items ?? []).OfType<ResponseInputMessage>().Reverse().Where(item => item.Role == ResponseRole.User))
            {
                if (message.Content.Parts?.Any(part => part is not InputTextPart) == true)
                    throw new ProviderRequestException("ScrapeLLM accepts only user text.", 422);
                prompt = message.Content.Text ?? string.Join('\n', (message.Content.Parts ?? []).OfType<InputTextPart>().Select(part => part.Text));
                if (!string.IsNullOrWhiteSpace(prompt)) break;
            }
        if (string.IsNullOrWhiteSpace(prompt)) throw new ProviderRequestException("ScrapeLLM requires a user prompt.", 422);

        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["prompt"] = prompt, ["country"] = "US" };
        foreach (var (name, value) in NativeMediaOptions.Read(Id, request.AdditionalProperties, Controls, legacyMetadata: true))
        {
            // The upstream query API accepts scalars, not JSON bodies or nested values.
            var scalar = value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
                _ => null
            };
            if (!string.IsNullOrWhiteSpace(scalar)) query[name] = scalar;
        }
        if (scraper == "chatgpt") query.TryAdd("markdown_json", "true");
        var path = $"scrapers/{scraper}?" + string.Join('&', query.Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}"));
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var upstream = await NativeHttp.GetAsync<JsonElement>(client, path, h => h.Add("X-API-Key", key), ct);
        if (upstream.ValueKind != JsonValueKind.Object) throw new JsonException("Expected a ScrapeLLM result object.");
        var raw = NativeMediaOptions.SafeResult(AgentWireMetadata.Safe(upstream), key);
        var text = scraper == "amazon_rufus"
            ? $"```json\n{JsonSerializer.Serialize(new { products = Array(Property(raw, "products")).ToArray(), related_questions = Array(Property(raw, "related_questions")).ToArray() }, Pretty)}\n```"
            : String(raw, "result_markdown") is { } markdown && !string.IsNullOrWhiteSpace(markdown) ? markdown : String(raw, "result") ?? "";

        var citations = new List<object>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Cite(string? url, string? title)
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0 && seen.Add(url!))
                citations.Add(new { type = "url_citation", url, title = title ?? url, start_index = 0, end_index = text.Length });
        }
        foreach (var field in SourceFields)
            foreach (var source in Array(Property(raw, field)))
                Cite(source.ValueKind == JsonValueKind.String ? source.GetString() : String(source, "url"), String(source, "title") ?? String(source, "text"));
        Cite(String(raw, "url"), String(raw, "scraper"));
        return (text, [.. citations], new { scraper, raw });
    }
}
