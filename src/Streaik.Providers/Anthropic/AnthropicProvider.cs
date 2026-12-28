using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.OpenAI.Models;

namespace Streaik.Providers.Anthropic;

public static class AnthropicRegistration
{
    public static IServiceCollection AddAnthropic(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, AnthropicProvider.Id, "https://api.anthropic.com/");
        return services.AddProvider<AnthropicProvider>(AnthropicProvider.Id);
    }
}

public sealed partial class AnthropicProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IMessagesProvider, IModelListingProvider, IGeneratedFilesProvider
{
    public const string Id = "anthropic";
    private const string FilesApiBeta = "files-api-2025-04-14";

    public async Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = RequireKey();
        var version = RequireVersion(request, headers);
        NormalizeProgrammaticCallers(request);
        using var client = clients.CreateClient(Id);
        void Auth(HttpRequestHeaders target) => Authenticate(target, key, version);
        var upstreamHeaders = await PrepareCodeExecutionAttachmentsAsync(request, client, Auth, headers, ct);
        return await NativeHttp.PostAsync<MessagesRequest, MessagesResponse>(client, "v1/messages", request, Auth, upstreamHeaders, MessagesJson.Default, ct);
    }

    public async IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var key = RequireKey();
        var version = RequireVersion(request, headers);
        NormalizeProgrammaticCallers(request);
        using var client = clients.CreateClient(Id);
        void Auth(HttpRequestHeaders target) => Authenticate(target, key, version);
        var upstreamHeaders = await PrepareCodeExecutionAttachmentsAsync(request, client, Auth, headers, ct);
        await foreach (var part in NativeHttp.StreamAsync<MessagesRequest, MessageStreamPart>(client, "v1/messages", request,
            Auth, upstreamHeaders, MessagesJson.Default,
            part => part.Type is "message_stop" or "error", ct)) yield return part;
    }

    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct) => ListModelsAsync(null, ct);

    public async IAsyncEnumerable<Model> ListModelsAsync(IReadOnlyDictionary<string, string>? headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var key = credentials.GetApiKey(Id);
        if (string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        const string activeModels = "v1/models?limit=1000&lifecycle%5B%5D=active";
        var path = activeModels;
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            var page = await NativeHttp.GetAsync<ModelPage>(client, path, h => Authenticate(h, key, "2026-10-21"), ct, ProviderModelJson.Options);
            foreach (var item in page.Data)
            {
                if (MediaHttp.String(item, "lifecycle") is { } lifecycle && lifecycle != "active") continue;
                if (item.Deserialize<Model>(ProviderModelJson.Options) is not { } model) continue;
                if (MediaHttp.String(item, "display_name") is { } name && !string.IsNullOrWhiteSpace(name)) model.Name = name;
                model.Created ??= ProviderModelJson.ReadCreated(item);
                yield return model;
            }

            if (!page.HasMore) break;
            if (page.LastId is not { Length: > 0 } cursor || !cursors.Add(cursor))
                throw new HttpRequestException("Invalid Anthropic model list cursor.");
            path = $"{activeModels}&after_id={Uri.EscapeDataString(cursor)}";
        }

        IReadOnlyList<Model> agents;
        try { agents = await ListManagedAgentModelsAsync(headers, ct); }
        catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or JsonException or IOException or OperationCanceledException)
        { yield break; } // The beta is optional for ordinary Claude credentials.
        foreach (var agent in agents) yield return agent;
    }

    public async Task<GeneratedFileMetadata> GetGeneratedFileAsync(string fileId, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        return await NativeHttp.GetAsync<GeneratedFileMetadata>(client, FilePath(fileId), h => AuthenticateFiles(h, headers), ct);
    }

    public async Task<HttpResponseMessage> DownloadGeneratedFileAsync(string fileId, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        using var request = new HttpRequestMessage(HttpMethod.Get, FilePath(fileId) + "/content");
        AuthenticateFiles(request.Headers, headers);
        return await NativeHttp.SendAsync(client, request, ct);
    }

    public static bool IsGeneratedFileId(string? fileId) => fileId is { Length: > 5 and <= 160 }
        && fileId.StartsWith("file_", StringComparison.Ordinal)
        && fileId.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    private static string FilePath(string fileId) => IsGeneratedFileId(fileId) ? $"v1/files/{Uri.EscapeDataString(fileId)}"
        : throw new ProviderRequestException("Invalid Anthropic file ID.");

    private void AuthenticateFiles(HttpRequestHeaders target, IReadOnlyDictionary<string, string> headers)
    {
        Authenticate(target, RequireKey(), RequireVersion(headers));
        target.Add("anthropic-beta", FilesApiBeta);
    }

    private string RequireKey() => credentials.GetApiKey(Id) is { } key && !string.IsNullOrWhiteSpace(key)
        ? key : throw new ProviderCredentialException(Id);

    private sealed record ModelPage(List<JsonElement> Data, [property: JsonPropertyName("has_more")] bool HasMore,
        [property: JsonPropertyName("last_id")] string? LastId);

    private static string RequireVersion(MessagesRequest request, IReadOnlyDictionary<string, string> headers)
    {
        if (request.MaxTokens <= 0) throw new ProviderRequestException("Anthropic requires a positive max_tokens value.");
        return RequireVersion(headers);
    }

    private static string RequireVersion(IReadOnlyDictionary<string, string> headers)
    {
        var version = headers.FirstOrDefault(header => header.Key.Equals("anthropic-version", StringComparison.OrdinalIgnoreCase)).Value;
        return !string.IsNullOrWhiteSpace(version) ? version : throw new ProviderRequestException("Anthropic requires the anthropic-version header.");
    }

    private static void Authenticate(HttpRequestHeaders headers, string key, string version)
    {
        headers.Add("x-api-key", key);
        headers.Add("anthropic-version", version);
    }
}
