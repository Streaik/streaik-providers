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
        ProviderServiceCollectionExtensions.AddClient(services, ZebracatProvider.Id, "https://api.zebracat.ai/api/v1/public/");
        PublicMediaDelivery.AddClient(services, ZebracatProvider.Assets);
        return services.AddProvider<ZebracatProvider>(ZebracatProvider.Id, "Idempotency-Key");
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
    private Task<Model[]>? imageModels;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var model in Models)
        {
            ct.ThrowIfCancellationRequested();
            yield return new() { Id = model.Id, Name = model.Name, Type = model.Type, OwnedBy = Id };
        }
        foreach (var model in await (imageModels ??= ReadImageModelsAsync(ct))) yield return model;
    }

    private async Task<Model[]> ReadImageModelsAsync(CancellationToken ct)
    {
        var key = credentials.GetApiKey(Id);
        if (string.IsNullOrWhiteSpace(key)) return [];
        try
        {
            using var client = clients.CreateClient(Id);
            using var response = await SendAsync(client, HttpMethod.Get, "media/models", null, key, new Dictionary<string, string>(), ct);
            var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
            if (Property(raw, "image") is not { ValueKind: JsonValueKind.Object } image
                || Property(image, "models") is not { ValueKind: JsonValueKind.Array } models) return [];

            // Clip engines, video presets and scene qualities are not image models or video input modes.
            var seen = Models.Select(model => model.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return models.EnumerateArray().Where(row => Property(row, "selectable").ValueKind == JsonValueKind.True)
                .Select(row => (Id: String(row, "key"), Name: String(row, "name")))
                .Where(row => !string.IsNullOrWhiteSpace(row.Id) && seen.Add(row.Id))
                .Select(row => new Model { Id = row.Id!, Name = row.Name ?? row.Id!, Type = "image", OwnedBy = Id }).ToArray();
        }
        // A catalog outage must not remove the fixed input modes or the default image alias.
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or OperationCanceledException)
        {
            return [];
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
        return !string.IsNullOrWhiteSpace(script) ? (script, SafeMetadata(raw, key)) : throw new JsonException("Zebracat returned no script.");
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
        foreach (var (name, value) in headers)
        {
            if (name.Equals("Idempotency-Key", StringComparison.OrdinalIgnoreCase))
            {
                if (method != HttpMethod.Post || path != "videos") continue;
                if (value.Length is 0 or > 255 || value.Any(char.IsControl))
                    throw new ProviderRequestException("Zebracat Idempotency-Key must be 1–255 characters without control characters.");
            }
            if (!request.Headers.Contains(name)) request.Headers.TryAddWithoutValidation(name, value);
        }
        return await NativeHttp.SendAsync(client, request, ct);
    }
}
