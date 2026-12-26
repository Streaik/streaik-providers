using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.EvalMatch;

public static class EvalMatchProviderRegistration
{
    public static IServiceCollection AddEvalMatch(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, EvalMatchProvider.Id, "https://evalmatch.com/");
        return services.AddProvider<EvalMatchProvider>(EvalMatchProvider.Id);
    }
}

internal sealed class EvalMatchProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IChatCompletionsProvider, INativeChatOptionsProvider
{
    internal const string Id = "evalmatch";
    public bool UsesScopedChatOptions => true;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        foreach (var (id, model) in await ReadModelsAsync(client, ct))
            yield return new() { Id = id, Type = "language", OwnedBy = Id, Name = String(model, "name") ?? id,
                Description = String(model, "description") };
    }

    private static async Task<Dictionary<string, JsonElement>> ReadModelsAsync(HttpClient client, CancellationToken ct)
    {
        var body = await NativeHttp.GetAsync<JsonElement>(client, "api/leaderboard.json", static _ => { }, ct);
        var rows = Property(body, "leaderboard");
        if (rows.ValueKind != JsonValueKind.Array) throw new JsonException("EvalMatch returned no leaderboard.");
        var models = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var row in rows.EnumerateArray())
            if (String(row, "mode") is "local" or "hosted" or "router"
                && Property(row, "byok_required").ValueKind == JsonValueKind.False
                && String(row, "id") is { } id && !string.IsNullOrWhiteSpace(id)) models.TryAdd(id, row);
        return models;
    }

    public async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        NativeTextTask.Validate(request);
        var documents = NativeDocumentChat.Read(request, allowUrl: true, providerValidatesUrl: true);
        var options = NativeDocumentChat.Options(request, Id, ["models", "pdf_url", "pdf_base64", "api_key", "async", "poll"]);
        var key = credentials.GetApiKey(Id) ?? "";
        using var client = clients.CreateClient(Id);
        var models = await ReadModelsAsync(client, ct);
        if (!models.TryGetValue(request.Model, out var model))
            throw new ProviderRequestException("This model is not available in the EvalMatch REST catalog.", 404);
        var router = String(model, "mode") == "router";
        var texts = new List<string>();
        var files = new List<object>();
        var usage = new List<JsonElement>();

        foreach (var doc in documents)
        {
            var payload = new Dictionary<string, JsonElement>(options);
            NativeMediaOptions.Set(payload, "model", request.Model);
            NativeMediaOptions.Set(payload, doc.Url is null ? "pdf_base64" : "pdf_url", doc.Url ?? doc.Base64!);
            var (body, upstream) = await NativeHttp.PostJsonAsync(client, "v1/parse", payload,
                string.IsNullOrWhiteSpace(key) ? static _ => { } : NativeHttp.Bearer(key), headers, Json, ct,
                errorText: raw => SafeError(raw, key, doc.Url));
            var safe = NativeMediaOptions.SafeResult(body, key, doc.Url);
            var safeHeaders = NativeMediaOptions.SafeResult(JsonSerializer.SerializeToElement(NativeHttp.SafeResponseMetadataHeaders(upstream), Json), key, doc.Url);
            var run = String(safe, "run_id");
            var clearedBy = String(safe, "cleared_by");
            if (Property(body, "cleared").ValueKind == JsonValueKind.False)
                throw Failure(HttpStatusCode.UnprocessableEntity, "evalmatch_uncleared", SafeError(body, key, doc.Url)
                    ?? (run is null ? "EvalMatch could not clear the document." : $"EvalMatch could not clear the document ({run})."));
            if (Property(body, "cleared").ValueKind != JsonValueKind.True || string.IsNullOrWhiteSpace(clearedBy) || clearedBy == "none")
                throw Failure(HttpStatusCode.BadGateway, "evalmatch_invalid_result", SafeError(body, key, doc.Url) ?? "EvalMatch did not return a synchronous parse result.");
            if (!router && !string.Equals(String(body, "cleared_by"), request.Model, StringComparison.Ordinal))
                throw Failure(HttpStatusCode.BadGateway, "evalmatch_model_mismatch", $"EvalMatch returned a different parser ({clearedBy}) for the pinned model.");
            var output = Property(safe, "output");
            texts.Add(String(output, "markdown") ?? String(output, "text")
                ?? throw Failure(HttpStatusCode.BadGateway, "evalmatch_invalid_result", "EvalMatch did not return document text."));
            files.Add(new { doc.Filename, doc.MediaType, response = safe, headers = safeHeaders });
            usage.Add(Property(body, "usage"));

            UpstreamHttpException Failure(HttpStatusCode status, string code, string message) => new(status, message)
                { NativeCode = code, RetryAfter = String(safeHeaders, "Retry-After") };
        }

        var result = NativeTextTask.Result(request.Model, Id, string.Join("\n\n", texts), new { files });
        var input = Total("prompt_tokens", "input_tokens");
        var outputTokens = Total("completion_tokens", "output_tokens");
        var total = Total("total_tokens", "total_tokens");
        if (input.HasValue || outputTokens.HasValue || total.HasValue)
            result.Usage = new() { PromptTokens = input ?? 0, CompletionTokens = outputTokens ?? 0,
                TotalTokens = total ?? (int)Math.Min(int.MaxValue, (long)(input ?? 0) + (outputTokens ?? 0)) };
        return result;

        int? Total(string name, string alternate)
        {
            long count = 0;
            foreach (var item in usage)
            {
                var metric = Property(item, name);
                if (metric.ValueKind == JsonValueKind.Undefined) metric = Property(item, alternate);
                if (metric.ValueKind != JsonValueKind.Number || !metric.TryGetInt32(out var n) || n < 0) return null;
                count += n;
            }
            return (int)Math.Min(count, int.MaxValue);
        }
    }

    private static string? SafeError(JsonElement raw, string key, string? url)
        => ProviderErrorText.FromJson(NativeMediaOptions.SafeResult(raw, key, url));

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        yield return NativeTextTask.Completed(await CompleteChatAsync(request, headers, ct));
    }
}
