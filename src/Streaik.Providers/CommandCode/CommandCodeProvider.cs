using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.OpenAI.Models.Decisions;
using Streaik.Providers.Decisions;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class CommandCodeProviderRegistration
{
    public static IServiceCollection AddCommandCode(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, CommandCodeProvider.Id, "https://api.commandcode.ai/provider/v1/");
        return services.AddProvider<CommandCodeProvider>(CommandCodeProvider.Id, "anthropic-version", "anthropic-beta", CommandCodeProvider.Zdr);
    }
}

internal sealed class CommandCodeProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id, errorCode: NativeErrorCode), IMessagesProvider, IResponsesProvider, IDecisionsProvider, INativeChatOptionsProvider
{
    internal const string Id = "commandcode";
    internal const string Zdr = "x-cmd-zdr", Session = "CommandCode-Session-Id";
    internal static readonly string[] SessionHeaders = [Session, "X-Claude-Code-Session-Id", "session-id", "session_id",
        "x-session-affinity", "x-deepseek-harness-session-id", "agent-session-id", "x-client-session-id", "x-session-id"];
    internal static bool ValidSession(string? id) => !string.IsNullOrWhiteSpace(id) && id.Length <= 256 && id.All(c => c is >= ' ' and <= '~');
    private static string? NativeErrorCode(JsonElement body) => String(Property(body, "error"), "code");
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01",
        providerOptionsEnvelope: true, requireTerminalEvent: true, errorCode: NativeErrorCode);
    internal DirectSystemOneProvider DecisionAdapter { get; } = new DecisionsAdapter(clients, credentials);

    // These are documented separately and are absent from the conversational catalog.
    private static readonly string[] Decisions = ["typesafe/jev", "typesafe/jev-1.14.0", "subquadratic/subq-snap-1.3"];
    internal sealed record Endpoints(bool Chat, bool Messages, bool Responses, bool Decision);

    private static Endpoints Routes(JsonElement item)
    {
        var routes = Property(item, "supported_endpoints");
        if (routes.ValueKind == JsonValueKind.Undefined)
            return Decisions.Contains(String(item, "id")) ? new(false, false, false, true) : new(true, true, false, false);
        var paths = MediaHttp.Array(routes).Where(e => e.ValueKind == JsonValueKind.String)
            .Select(e => e.GetString()!.Trim('/')).Select(s => s.StartsWith("v1/", StringComparison.Ordinal) ? s[3..] : s).ToHashSet();
        return new(paths.Contains("chat/completions"), paths.Contains("messages"), paths.Contains("responses"), paths.Contains("systemone"));
    }

    internal async Task<Endpoints> ResolveAsync(string model, CancellationToken ct)
    {
        if (Decisions.Contains(model)) return new(false, false, false, true);
        var body = await FetchModelsAsync(ApiKey(), ct);
        foreach (var item in MediaHttp.Array(Property(body, "data")))
            if (String(item, "id") == model && IsModelAvailable(item)) return Routes(item);
        throw new ProviderRequestException("Unknown CommandCode model.", 404);
    }

    protected override bool HasPublicCatalog => true;
    protected override bool AcceptChatOptionEnvelopes => true;

    protected override IEnumerable<string?> ReadModelTypes(JsonElement model)
    {
        var routes = Routes(model);
        if (routes.Chat || routes.Messages || routes.Responses) yield return "language";
        if (routes.Decision) yield return "decision";
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var listed = new HashSet<string>();
        await foreach (var model in base.ListModelsAsync(ct))
        {
            listed.Add(model.Id);
            yield return model;
        }
        foreach (var model in Decisions.Except(listed))
            yield return new Model { Id = model, Name = model, OwnedBy = Id, Type = "decision" };
    }

    protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.GetAsync<JsonElement>(client, "models", string.IsNullOrWhiteSpace(key) ? _ => { } : Bearer(key), ct);
    }

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamMessageAsync(request, headers, ct);

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamResponseAsync(request, headers, ct);

    public Task<DecisionResponse> DecideAsync(DecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => DecisionAdapter.DecideAsync(request, headers, ct);

    public Task<OpenAIDecisionResponse> DecideAsync(OpenAIDecisionRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => DecisionAdapter.DecideAsync(request, headers, ct);

    private sealed class DecisionsAdapter(IHttpClientFactory clients, IProviderCredentials credentials)
        : DirectSystemOneProvider(clients, credentials, Id)
    {
        protected override string DecisionPath => "systemone";
        protected override int QuestionLimit => 100;
        protected override bool ForwardDirectHeaders => true;
        protected override Task<(JsonElement Body, Dictionary<string, string?> Headers)> PostDecisionAsync(HttpClient client,
            JsonElement payload, string key, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
            => NativeHttp.PostJsonAsync(client, DecisionPath, payload, NativeHttp.Bearer(key), headers, WireJson, ct, errorCode: NativeErrorCode);

        protected override async Task ValidateModelAsync(string model, CancellationToken ct)
        {
            if (Decisions.Contains(model)) return;
            using var client = clients.CreateClient(Id);
            var body = await NativeHttp.GetAsync<JsonElement>(client, "models", NativeHttp.Bearer(RequiredKey(credentials, Id)), ct);
            if (!MediaHttp.Array(Property(body, "data")).Any(item => String(item, "id") == model && Routes(item).Decision))
                throw new ProviderRequestException("Select a CommandCode System One model.", 422);
        }

        protected override JsonElement BuildPayload(string model, JsonElement state, JsonElement images, JsonElement textState, Dictionary<string, object> questions)
            => JsonSerializer.SerializeToElement(new { model, state, questions }, WireJson);
    }
}
