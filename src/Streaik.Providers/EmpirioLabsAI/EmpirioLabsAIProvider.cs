using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.EmpirioLabsAI;

public static class EmpirioLabsAIProviderRegistration
{
    public static IServiceCollection AddEmpirioLabsAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, EmpirioLabsAIProvider.Id, "https://api.empiriolabs.ai/v1/");
        PublicMediaDelivery.AddClient(services, EmpirioLabsAIProvider.Assets);
        return services.AddProvider<EmpirioLabsAIProvider>(EmpirioLabsAIProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class EmpirioLabsAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IResponsesProvider, IMessagesProvider, IRerankingProvider
{
    internal const string Id = "empiriolabsai", Assets = "empiriolabsai-assets", Manus = "manus";
    private readonly BearerTextEndpoints _text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01");
    private const int AudioLimit = 25 * 1024 * 1024, ImageLimit = 24 * 1024 * 1024, VideoLimit = 64 * 1024 * 1024;

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.CreateResponseAsync(request, headers, ct);
    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.StreamResponseAsync(request, headers, ct);
    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.CreateMessageAsync(request, headers, ct);
    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.StreamMessageAsync(request, headers, ct);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        await foreach (var model in base.ListModelsAsync(ct))
            if (!IsManus(model.Id)) yield return model;
        yield return new() { Id = Manus, Name = "Manus", OwnedBy = "EmpirioLabs", Type = "language", Tags = ["agent"],
            Description = "EmpirioLabsAI's asynchronous Manus agent." };
    }

    internal static bool IsManus(string model) => model.Equals(Manus, StringComparison.OrdinalIgnoreCase);

    protected override JsonElement EmbeddingMetadataBody(JsonElement body) => NativeMediaOptions.SafeResult(body, ApiKey());

    public async Task<RerankingResponse> RerankAsync(RerankingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var documents = request.Documents?.Values ?? default;
        if (documents.ValueKind != JsonValueKind.Array || documents.GetArrayLength() == 0 || request.TopN is <= 0)
            throw new ProviderRequestException("EmpirioLabsAI rerank requires documents and a positive topN when supplied.");
        var payload = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, RerankFields);
        Set(payload, "model", request.Model);
        Set(payload, "query", request.Query);
        Set(payload, "documents", documents);
        if (request.TopN is { } top) Set(payload, "top_n", top);
        var result = await PostAsync("reranks", payload, headers, ct);
        var safe = SafeMedia(result.Body);
        return new() { Ranking = Array(Property(Property(safe, "output"), "results")).Select(item => ReadRank(item, documents.GetArrayLength())).ToArray(),
            Warnings = [], ProviderMetadata = NativeMediaOptions.Metadata(Id, safe),
            Response = new() { Id = String(safe, "request_id"), ModelId = request.Model, Timestamp = DateTime.UtcNow, Headers = result.Headers, Body = safe } };
    }

    private static readonly HashSet<string> RerankFields = new(StringComparer.OrdinalIgnoreCase) { "model", "query", "documents", "top_n", "topN" };
    private static RerankingRanking ReadRank(JsonElement item, int count)
    {
        if (Integer(item, "index") is not { } index || index < 0 || index >= count || Number(item, "relevance_score") is not { } score
            || !double.IsFinite(score) || Math.Abs(score) > float.MaxValue) throw new JsonException("Invalid EmpirioLabsAI ranking entry.");
        return new() { Index = index, RelevanceScore = (float)score };
    }

    private sealed record Result(JsonElement Body, Dictionary<string, string> Headers);
    private Task<Result> PostAsync(string path, Dictionary<string, JsonElement> payload, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ReadAsync(HttpMethod.Post, path, JsonContent.Create(payload, options: Json), headers, ct);

    private async Task<Result> ReadAsync(HttpMethod method, string path, HttpContent? content, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        using var response = await SendAsync(client, method, path, content, "Bearer", ApiKey(), headers, ct);
        var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        if (body.ValueKind != JsonValueKind.Object) throw new JsonException("EmpirioLabsAI did not return a JSON object.");
        return new(body, NativeHttp.SafeResponseMetadataHeaders(response));
    }

    private async Task<Result> CompleteJobAsync(Result result, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (Status(result.Body) is "completed" or "succeeded") return result;
        if (Failed(Status(result.Body))) throw new JsonException(Error(result.Body));
        if (String(result.Body, "job_id") is not { } job) return result;
        var path = JobPath(job);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        while (true)
        {
            result = await ReadAsync(HttpMethod.Get, path, null, headers, timeout.Token);
            var status = Status(result.Body);
            if (status is "completed" or "succeeded") return result;
            if (Failed(status)) throw new JsonException(Error(result.Body));
            await Task.Delay(TimeSpan.FromSeconds(1), timeout.Token);
        }
    }

    private string Error(JsonElement body) => ProviderErrorText.Sanitize(String(Property(body, "error"), "message")
        ?? String(body, "error") ?? String(body, "message"), [ApiKey()]) ?? "EmpirioLabsAI job failed.";
    private static string? Status(JsonElement body) => String(body, "status")?.ToLowerInvariant();
    private static bool Failed(string? status) => status is "failed" or "error" or "cancelled" or "canceled" or "stopped" or "expired";
    private static bool ValidId(string value) => value.Length is > 0 and <= 256 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
    private static string JobPath(string id) => ValidId(id) ? $"jobs/{id}" : throw new JsonException("Invalid EmpirioLabsAI job ID.");

    private static JsonElement PayloadRoot(JsonElement root)
    {
        foreach (var key in new[] { "result", "output", "data" })
            if (Property(root, key) is { ValueKind: JsonValueKind.Object } value) return value;
        return root;
    }

    private JsonElement SafeMedia(JsonElement body)
    {
        var key = ApiKey();
        var safe = NativeMediaOptions.SafeResult(body, key);
        foreach (var asset in SignedUrls(body).Distinct(StringComparer.Ordinal)) safe = NativeMediaOptions.SafeResult(safe, key, asset);
        return safe;

        static IEnumerable<string> SignedUrls(JsonElement item)
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { } value
                && Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" && uri.Query.Length > 0)
                yield return value;
            if (item.ValueKind == JsonValueKind.Array)
                foreach (var child in item.EnumerateArray().SelectMany(SignedUrls)) yield return child;
            else if (item.ValueKind == JsonValueKind.Object)
                foreach (var child in item.EnumerateObject().SelectMany(field => SignedUrls(field.Value))) yield return child;
        }
    }

    private static void Set<T>(Dictionary<string, JsonElement> payload, string name, T value) => NativeMediaOptions.Set(payload, name, value);
    private static double? Number(JsonElement body, string name) => Property(body, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out var n) ? n : null;
    private static int? Integer(JsonElement body, string name) => Property(body, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var n) ? n : null;
}
