using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class NeevCloudRegistration
{
    public static IServiceCollection AddNeevCloud(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, NeevCloudProvider.Id, "https://inference.ai.neevcloud.com/");
        return services.AddProvider<NeevCloudProvider>(NeevCloudProvider.Id, "OrgID", "ProjectID", "anthropic-version", "anthropic-beta");
    }
}

internal sealed class NeevCloudProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id, "v1/"), INativeChatOptionsProvider, IResponsesProvider, IMessagesProvider, ISpeechProvider
{
    internal const string Id = "neevcloud";
    private const string Messages = "anthropic/v1/messages", Responses = "v1/responses", Speech = "v1/audio/speech";
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, messagesPath: Messages, responsesPath: Responses,
        defaultAnthropicVersion: "2023-06-01", providerOptionsEnvelope: true, legacyMetadata: true, prepare: Prepare);
    protected override bool AcceptChatOptionEnvelopes => true;
    public bool UsesScopedChatOptions => true;

    private static void Prepare(string path, Dictionary<string, JsonElement> body)
    {
        if (path != Responses) return;
        if (body.Any(p => p.Key switch
        {
            "store" or "background" => p.Value.ValueKind is not (JsonValueKind.False or JsonValueKind.Null),
            "previous_response_id" or "conversation" or "prompt" => p.Value.ValueKind != JsonValueKind.Null,
            _ => false
        })) throw new ProviderRequestException("NeevCloud Responses requires stateless input.", 422);
        // Leave native tools (including function namespaces) intact for provider validation.
    }

    private static TextRouterProvider.Offering Describe(JsonElement row)
    {
        var routes = Array(Property(Property(row, "attributes"), "supported_apis"))
            .Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()).ToHashSet(StringComparer.Ordinal);
        return new(routes.Contains("/v1/chat/completions"), routes.Contains("/" + Responses), routes.Contains("/" + Messages),
            Speech: routes.Contains("/" + Speech));
    }

    private async Task<JsonElement> GetAsync(string path, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new("Bearer", ApiKey());
        foreach (var (key, value) in headers)
            if (key.ToLowerInvariant() is "orgid" or "projectid") request.Headers.Add(key, value);
        using var response = await NativeHttp.SendAsync(client, request, ct);
        return await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
    }

    public override IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct) => ListModelsAsync(new Dictionary<string, string>(), ct);

    internal async IAsyncEnumerable<Model> ListModelsAsync(IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        var result = await GetAsync("v1/models", headers, ct);
        var seen = new HashSet<(string, string)>();
        foreach (var row in Array(Property(result, "data")))
        {
            if (String(row, "id") is not { Length: > 0 } model) continue;
            var window = Property(Property(row, "attributes"), "context_window");
            foreach (var type in Describe(row).Types())
                if (seen.Add((model, type))) yield return new() { Id = model, Type = type, Name = String(row, "name") ?? model,
                    OwnedBy = String(row, "owned_by") ?? Id, Created = ProviderModelJson.ReadCreated(row),
                    ContextWindow = window.ValueKind == JsonValueKind.Number && window.TryGetInt32(out var n) && n > 0 ? n : null };
        }
    }

    // The provider is scoped. A chat-to-speech bridge uses the same model and request headers twice.
    private sealed record Resolved(string Model, IReadOnlyDictionary<string, string> Headers, TextRouterProvider.Offering Routes);
    private Resolved? resolved;

    internal async Task<TextRouterProvider.Offering> ResolveAsync(string model, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (resolved is { } prior && prior.Model == model && ReferenceEquals(prior.Headers, headers)) return prior.Routes;
        if (model is "" or "." or "..") throw new ProviderRequestException("Invalid NeevCloud model.");
        var row = await GetAsync("v1/models/" + Uri.EscapeDataString(model), headers, ct);
        if (String(row, "id") != model) throw new ProviderRequestException("Unexpected NeevCloud model.", 502);
        var routes = Describe(row);
        resolved = new(model, headers, routes);
        return routes;
    }

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(request, headers, ct);
    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamResponseAsync(request, headers, ct);
    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateMessageAsync(request, headers, ct);
    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamMessageAsync(request, headers, ct);

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, new HashSet<string>(), legacyMetadata: true);
        var format = request.ResponseFormat ?? NativeMediaOptions.StringOption(options, "response_format") ?? "mp3";
        var speed = request.Speed ?? (options.TryGetValue("speed", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetDouble() : 1);
        if (format != "mp3" || speed is < 0.25 or > 4 || string.IsNullOrWhiteSpace(request.Input))
            throw new ProviderRequestException("NeevCloud requires text, MP3 and speed between 0.25 and 4.", 422);
        if (!(await ResolveAsync(request.Model, headers, ct)).Speech) throw new ProviderRequestException("Not a NeevCloud speech model.", 422);
        var body = new { model = request.Model, input = request.Input, voice = request.Voice ?? NativeMediaOptions.StringOption(options, "voice") ?? "alloy", response_format = format, speed };
        using var client = CreateClient();
        using var message = NativeHttp.Post(Speech, body, ChatAuth(), headers, Json, "audio/mpeg");
        return await NativeHttp.SendAsync(client, message, ct);
    }
}
