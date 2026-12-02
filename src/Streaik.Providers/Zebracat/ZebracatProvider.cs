using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class ZebracatProviderRegistration
{
    public static IServiceCollection AddZebracat(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ZebracatProvider.Id, "https://api.zebracat.ai/v1/");
        PublicMediaDelivery.AddClient(services, ZebracatProvider.Assets);
        return services.AddProvider<ZebracatProvider>(ZebracatProvider.Id);
    }
}

internal sealed partial class ZebracatProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IChatCompletionsProvider, INativeChatOptionsProvider, IImageModelRoutingProvider, IStreamingImagesProvider, IVideoProvider
{
    internal const string Id = "zebracat";
    internal const string Assets = "zebracat-assets";
    private const string ScriptModel = "script-generator";
    private const string ImageModel = "generate-image";
    private static readonly (string Id, string Name, string Type)[] Models =
    [
        (ImageModel, "Generate AI Image", "image"),
        (ScriptModel, "Generate Voice-Over Script", "language"),
        ("idea", "Idea to Video", "video"),
        ("script", "Script to Video", "video"),
        ("blog", "Blog or URL to Video", "video")
    ];
    private static readonly HashSet<string> ScriptFields = new(StringComparer.OrdinalIgnoreCase)
        { "idea", "model", "messages", "input", "stream", "store", "stream_options", "metadata" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        foreach (var model in Models)
        {
            ct.ThrowIfCancellationRequested();
            yield return new() { Id = model.Id, Name = model.Name, Type = model.Type, OwnedBy = Id };
        }
    }

    public async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (script, raw) = await GenerateScriptAsync(request, headers, ct);
        return new()
        {
            Id = $"chatcmpl-{Guid.NewGuid():N}", Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Model = request.Model,
            Choices = [new() { Index = 0, FinishReason = "stop", Message = new() { Role = "assistant", Content = script } }],
            AdditionalProperties = ProviderMetadataFields(raw)
        };
    }

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await CompleteChatAsync(request, headers, ct);
        yield return new()
        {
            Id = result.Id, Created = result.Created, Model = result.Model,
            Choices = [new() { Index = 0, Delta = new() { Role = "assistant", Content = result.Choices.Single().Message.Content } }]
        };
        yield return new()
        {
            Id = result.Id, Created = result.Created, Model = result.Model, AdditionalProperties = result.AdditionalProperties,
            Choices = [new() { Index = 0, FinishReason = "stop", Delta = new() }]
        };
    }

    private async Task<(string Script, JsonElement Raw)> GenerateScriptAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!string.Equals(request.Model, ScriptModel, StringComparison.OrdinalIgnoreCase))
            throw new ProviderRequestException("Unsupported Zebracat text model.", 422);
        if (request.Tools?.Any() == true || request.Functions?.Any() == true || request.ResponseFormat is not null || request.NumberOfChoices is > 1)
            throw new ProviderRequestException("Zebracat script generation does not support tools, structured output, or multiple choices.", 422);
        var idea = LatestIdea(request);
        var payload = NativeMediaOptions.Read(Id, request.AdditionalProperties, ScriptFields);
        NativeMediaOptions.Set(payload, "idea", idea);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var response = await SendAsync(client, HttpMethod.Post, "script_generator", payload, key, headers, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var script = String(raw, "script");
        return !string.IsNullOrWhiteSpace(script) ? (script, NativeMediaOptions.SafeResult(raw, key)) : throw new JsonException("Zebracat returned no script.");
    }

    private static string LatestIdea(ChatCompletionOptions request)
    {
        foreach (var message in request.Messages.Reverse().Where(message => message.Role == "user"))
        {
            var content = message.Content;
            if (content.Parts?.Any(part => part is not ChatMessageTextPart) == true)
                throw new ProviderRequestException("Zebracat script generation accepts text only.", 422);
            var text = content.Parts is { } parts
                ? string.Join('\n', parts.OfType<ChatMessageTextPart>().Select(part => part.Text).Where(text => !string.IsNullOrWhiteSpace(text)))
                : content.Text;
            if (!string.IsNullOrWhiteSpace(text)) return text;
        }
        throw new ProviderRequestException("Zebracat script generation requires text in the latest user message.");
    }

    private static Dictionary<string, JsonElement> ProviderMetadataFields(JsonElement raw)
        => new() { ["providerMetadata"] = JsonSerializer.SerializeToElement(NativeMediaOptions.Metadata(Id, raw), Json) };

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string path,
        Dictionary<string, JsonElement>? payload, string key, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path) { Content = payload is null ? null : JsonContent.Create(payload, options: Json) };
        request.Headers.TryAddWithoutValidation("X-API-KEY", key);
        NativeHttp.ApplyHeaders(request, headers);
        return await NativeHttp.SendAsync(client, request, ct);
    }
}
