using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.LangbasePipe;

public static class LangbasePipeProviderRegistration
{
    public static IServiceCollection AddLangbasePipe(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, LangbasePipeProvider.Id, "https://api.langbase.com/v1/");
        return services.AddProvider<LangbasePipeProvider>(LangbasePipeProvider.Id);
    }
}

internal sealed class LangbasePipeProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "langbasepipe";
    private const string DefaultPipe = "pipe"; // A pipe-specific key can select the pipe by itself.
    protected override string ChatEndpointPath => "pipes/run";

    public override IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct)
        => StaticModelListing.ListAsync(Id, ConfiguredApiKey(), ct);

    protected override object BuildCompatiblePayload(ChatCompletionOptions request, bool stream)
    {
        var body = NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);
        body.Remove("model");
        if (request.Model != DefaultPipe) body["name"] = JsonSerializer.SerializeToElement(request.Model);
        return body;
    }

    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        PrepareCompatibleRequest(request);
        using var outbound = NativeHttp.Post(ChatEndpointPath, BuildCompatiblePayload(request, false), ChatAuth(), headers, Json, "application/json");
        using var response = await NativeHttp.SendAsync(client, outbound, ct);
        var root = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var raw = Property(root, "raw");
        var completion = raw.ValueKind == JsonValueKind.Object ? raw : root;
        ChatCompletion result;
        if (Property(completion, "choices").ValueKind == JsonValueKind.Array)
            result = completion.Deserialize<ChatCompletion>(Json)!;
        else if (String(root, "completion") is { } text)
            result = new() { Choices = [new() { FinishReason = "stop", Message = new() { Content = text } }] };
        else
            throw new JsonException("Langbase returned neither a chat completion nor pipe output.");

        result.Model ??= request.Model;
        result.Id ??= $"chatcmpl_{Guid.NewGuid():N}";
        if (result.Created == 0) result.Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var wrapped = raw.ValueKind == JsonValueKind.Object || Property(root, "choices").ValueKind != JsonValueKind.Array;
        var thread = ThreadId(response) ?? String(root, "threadId");
        if (wrapped || thread is not null)
            AddMetadata(result.AdditionalProperties ??= [], thread, wrapped ? root : null);
        return result;
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = CreateClient();
        PrepareCompatibleRequest(request);
        using var outbound = NativeHttp.Post(ChatEndpointPath, BuildCompatiblePayload(request, true), ChatAuth(), headers, Json, "text/event-stream");
        using var response = await NativeHttp.SendAsync(client, outbound, ct);
        var thread = ThreadId(response);
        await foreach (var part in NativeHttp.ReadSseAsync<ChatCompletionUpdate>(response, Json, _ => false, ct))
        {
            if (thread is not null) AddMetadata(part.AdditionalProperties ??= [], thread, null);
            yield return part;
        }
    }

    private static string? ThreadId(HttpResponseMessage response)
        => response.Headers.TryGetValues("lb-thread-id", out var values) ? values.FirstOrDefault() : null;

    private static void AddMetadata(Dictionary<string, JsonElement> extensions, string? thread, JsonElement? wrapper)
    {
        var scopes = Fields(extensions.GetValueOrDefault("providerMetadata"));
        var native = Fields(scopes.GetValueOrDefault(Id));
        if (wrapper is { } raw) native.TryAdd("body", raw);
        if (thread is not null) native["threadId"] = JsonSerializer.SerializeToElement(thread);
        scopes[Id] = JsonSerializer.SerializeToElement(native);
        extensions["providerMetadata"] = JsonSerializer.SerializeToElement(scopes);
    }

    private static Dictionary<string, JsonElement> Fields(JsonElement value)
        => value.ValueKind == JsonValueKind.Object ? value.EnumerateObject().ToDictionary(p => p.Name, p => p.Value) : [];
}
