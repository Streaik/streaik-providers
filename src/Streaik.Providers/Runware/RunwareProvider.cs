using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.Runware;

public static class RunwareRegistration
{
    public static IServiceCollection AddRunware(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, RunwareProvider.Id, "https://api.runware.ai/v1/");
        PublicMediaDelivery.AddClient(services, RunwareProvider.Assets);
        services.AddMemoryCache();
        return services.AddProvider<RunwareProvider>(RunwareProvider.Id);
    }
}

internal sealed partial class RunwareProvider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "runware", Assets = "runware-assets";
    protected override bool AcceptChatOptionEnvelopes => true;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        foreach (var model in await CatalogAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            yield return model;
        }
    }

    internal async Task<string?> ResolveModelTypeAsync(string model, CancellationToken ct)
    {
        var matches = (await CatalogAsync(ct)).Where(entry => entry.Id == model).ToArray();
        // A conversational model is the default when an AIR ID supports multiple outputs.
        return matches.FirstOrDefault(entry => entry.Type == "language")?.Type ?? matches.FirstOrDefault()?.Type;
    }

    private async Task<Model[]> CatalogAsync(CancellationToken ct)
    {
        var key = ApiKey();
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        return (await cache.GetOrCreateAsync((Id, fingerprint), async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10);
            (string Search, string? Category, string Output, string Type)[] definitions =
                [("tts", "audio", "audio", "speech"), ("video", "video", "video", "video"), ("ai", "text", "text", "language"), ("image", null, "image", "image")];
            var tasks = definitions.Select(definition =>
            {
                var task = TaskBody("modelSearch", Guid.NewGuid());
                Set(task, "search", definition.Search);
                Set(task, "limit", 100);
                if (definition.Category is { } category) Set(task, "category", category);
                return task;
            }).ToArray();
            var result = await SendTasksAsync(tasks, key, EmptyHeaders, ct);
            if (Array(Property(result.Body, "errors")).Any()) throw new IOException("Runware model discovery failed.");
            var replies = Array(Property(result.Body, "data")).ToArray();
            var seen = new HashSet<(string, string)>();
            var models = new List<Model>();
            for (var index = 0; index < tasks.Length; index++)
            {
                var (_, _, output, type) = definitions[index];
                var taskId = TaskId(tasks[index]["taskUUID"]);
                var reply = replies.FirstOrDefault(row => TaskId(Property(row, "taskUUID")) == taskId && String(row, "taskType") == "modelSearch");
                if (Property(reply, "results") is not { ValueKind: JsonValueKind.Array } rows)
                    throw new JsonException("Runware returned an incomplete model search.");
                foreach (var row in rows.EnumerateArray())
                {
                    if (Property(row, "private").ValueKind != JsonValueKind.False || String(row, "air") is not { Length: > 0 } model
                        || !Array(Property(row, "capabilities")).Any(capability => capability.ValueKind == JsonValueKind.String
                            && capability.GetString() is { } value && value.StartsWith("io:", StringComparison.OrdinalIgnoreCase)
                            && value.EndsWith("-to-" + output, StringComparison.OrdinalIgnoreCase)) || !seen.Add((model, type))) continue;
                    models.Add(new() { Id = model, Name = String(row, "name") ?? model, Description = String(row, "comment"),
                        OwnedBy = String(Property(row, "creator"), "name") ?? model.Split(':', 2)[0], Type = type,
                        Created = Epoch(row, "updatedDateUnixTimestamp") ?? Epoch(row, "addedUnixTimestamp"), Tags = type == "video" ? ["video"] : null });
                }
            }
            return models.ToArray();
        }))!;
    }

    private static long? Epoch(JsonElement row, string name)
        => Property(row, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var number) && number > 0 ? number : null;

    private static readonly IReadOnlyDictionary<string, string> EmptyHeaders = new Dictionary<string, string>();

    private sealed record TaskResult(JsonElement Body, Dictionary<string, string> Headers);

    private async Task<TaskResult> SendTasksAsync(Dictionary<string, JsonElement>[] tasks, string key,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        using var request = NativeHttp.Post("", tasks, Bearer(key), headers, Json, "application/json");
        using var response = await NativeHttp.SendAsync(client, request, ct);
        var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        if (body.ValueKind != JsonValueKind.Object) throw new JsonException("Runware returned an invalid task response.");
        return new(body, NativeHttp.SafeResponseMetadataHeaders(response));
    }

    private static Guid? TaskId(JsonElement value) => value.ValueKind == JsonValueKind.String && value.TryGetGuid(out var id) ? id : null;

    private static Dictionary<string, JsonElement> TaskBody(string type, Guid taskId)
        => new(StringComparer.Ordinal) { ["taskType"] = JsonSerializer.SerializeToElement(type, Json), ["taskUUID"] = JsonSerializer.SerializeToElement(taskId, Json) };
}
