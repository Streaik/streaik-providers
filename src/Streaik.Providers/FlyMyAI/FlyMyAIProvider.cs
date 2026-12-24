using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.FlyMyAI;

public static class FlyMyAIRegistration
{
    public static IServiceCollection AddFlyMyAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, FlyMyAIProvider.Id, "https://api.flymy.ai/");
        ProviderServiceCollectionExtensions.AddClient(services, FlyMyAIProvider.Backend, "https://backend.flymy.ai/");
        return services.AddProvider<FlyMyAIProvider>(FlyMyAIProvider.Id, "Idempotency-Key");
    }
}

internal sealed partial class FlyMyAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "flymyai";
    internal const string Backend = "flymyai-backend";
    private const string AgentsPath = "api/v1/agents/";
    private const string AgentPrefix = "agents/";
    private const string CompilationPrefix = "compilations/";

    internal static bool IsAgent(string model) => model.StartsWith(AgentPrefix, StringComparison.Ordinal)
        || model.StartsWith(CompilationPrefix, StringComparison.Ordinal);

    protected override bool AcceptChatOptionEnvelopes => true;

    protected override async Task<string> ResolveChatEndpointAsync(ChatCompletionOptions request, CancellationToken ct)
    {
        var model = (await ChatModelsAsync(ct)).FirstOrDefault(row => row.Id == request.Model)
            ?? throw new ProviderRequestException("Select a FlyMyAI chat model from the catalog.", 422);
        request.Model = model.WireModel;
        return model.Path;
    }

    // Keep the agent-only HTTP header off the inference host.
    public override Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => base.CompleteChatAsync(request, InferenceHeaders(headers), ct);

    public override IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => base.StreamChatAsync(request, InferenceHeaders(headers), ct);

    private static Dictionary<string, string> InferenceHeaders(IReadOnlyDictionary<string, string> headers)
        => headers.Where(header => !header.Key.Equals("Idempotency-Key", StringComparison.OrdinalIgnoreCase)).ToDictionary();

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var row in await ChatModelsAsync(ct)) yield return row.Card;
        if (OptionalApiKey() is not { Length: > 0 } key) yield break;

        // flymyai 1.2.0rc31: Agent list rows carry the schemas; detail adds tools and the prompt.
        using var client = CreateClient(Backend);
        const string listPath = AgentsPath + "tasks/?pagination=cursor&page_size=100";
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<Guid>();
        var path = listPath;
        for (var page = 0; page < 100; page++)
        {
            var raw = await NativeHttp.GetAsync<JsonElement>(client, path, AgentAuth(key), ct);
            var rows = raw.ValueKind == JsonValueKind.Array ? raw : Property(raw, "results");
            var next = Property(raw, "next_cursor");
            if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > 100
                || raw.ValueKind != JsonValueKind.Array && (!ValidCursor(next) || !ValidCursor(Property(raw, "previous_cursor"))))
                throw new JsonException("FlyMyAI returned an invalid agent list page.");
            foreach (var row in rows.EnumerateArray())
            {
                if (!Guid.TryParseExact(String(row, "uuid"), "D", out var uuid) || !seen.Add(uuid)) continue;
                var name = String(row, "name") ?? uuid.ToString("D");
                yield return new()
                {
                    Id = $"{AgentPrefix}{uuid:D}", Name = AgentWireMetadata.VisibleText(name, key, true),
                    Type = "language", Tags = ["agent"], OwnedBy = Id,
                    Description = AgentWireMetadata.VisibleText(String(row, "preview") ?? String(row, "input_description") ?? "", key, true)
                };
            }
            if (next.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) yield break;
            var cursor = next.GetString()!;
            if (!cursors.Add(cursor)) throw new JsonException("FlyMyAI repeated an agent list cursor.");
            path = listPath + "&cursor=" + Uri.EscapeDataString(cursor);
        }
        throw new JsonException("FlyMyAI exceeded the agent list page limit.");
    }

    private static bool ValidCursor(JsonElement value) => value.ValueKind == JsonValueKind.Null
        || value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 and <= 1024 } cursor
        && !string.IsNullOrWhiteSpace(cursor) && !cursor.Any(char.IsControl);

    private async Task<List<ChatRow>> ChatModelsAsync(CancellationToken ct)
    {
        using var client = CreateClient(Backend);
        var raw = await NativeHttp.GetAsync<JsonElement>(client, "api/v1/demo/catalog/", _ => { }, ct);
        var result = new List<ChatRow>();
        foreach (var row in Array(Property(raw, "results")))
        {
            var openai = Property(row, "openai");
            if (!Array(Property(row, "tags")).Any(tag => tag.ValueKind == JsonValueKind.String && tag.GetString() == "Large Language Models (LLMs)")
                || String(openai, "endpoint") != "chat.completions"
                || String(row, "name") is not { Length: > 0 } name || !Slug(name)
                || String(row, "owner") is not { Length: > 0 } owner || !Slug(owner)
                || String(openai, "model") is not { Length: > 0 } wireModel) continue;
            var path = $"api/v1/{owner}/{name}/openai/v1";
            if (String(openai, "base_url")?.TrimEnd('/') != "https://api.flymy.ai/" + path) continue;
            var id = owner == Id ? name : $"{owner}/{name}";
            if (IsAgent(id)) continue;
            result.Add(new(id, wireModel, path + "/chat/completions", new()
            {
                Id = id, Name = String(row, "title") ?? name, Type = "language", OwnedBy = owner,
                Description = String(row, "description")
            }));
        }
        return result;
    }

    private static bool Slug(string value) => value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    private static Action<System.Net.Http.Headers.HttpRequestHeaders> AgentAuth(string key)
        => headers => headers.Add("X-API-KEY", key);

    private sealed record ChatRow(string Id, string WireModel, string Path, Model Card);
}
