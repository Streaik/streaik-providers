using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Databricks;

public static class DatabricksRegistration
{
    public static IServiceCollection AddDatabricks(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, "databricks", (sp, client) =>
        {
            var supplied = sp.RequestSetting("databricks", "Workspace");
            var workspace = supplied ?? Workspace(sp.GetRequiredService<IConfiguration>());
            if (workspace is not { Length: > 0 and <= 63 } || !char.IsAsciiLetterOrDigit(workspace[0])
                || !char.IsAsciiLetterOrDigit(workspace[^1]) || !workspace.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
                throw supplied is null
                    ? new ProviderRequestException("Configure Providers:databricks:Endpoint with the Databricks workspace hostname label.", 503)
                    : new ProviderRequestException("Databricks Workspace must be a workspace hostname label without the cloud.databricks.com suffix.");
            client.BaseAddress = new Uri($"https://{workspace}.cloud.databricks.com/");
        });
        return services.AddProvider<DatabricksProvider>("databricks", "anthropic-version", "anthropic-beta");
    }

    internal static string? Workspace(IConfiguration config) => config["Providers:databricks:Endpoint"] ?? config["DATABRICKS_ENDPOINT"];
}

internal sealed class DatabricksProvider(IHttpClientFactory clients, IProviderCredentials credentials, IConfiguration config,
    IProviderRequestSettings? requestSettings = null)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, Mlflow), IResponsesProvider, IMessagesProvider
{
    private const string Id = "databricks";
    private const string Mlflow = "ai-gateway/mlflow/v1/";
    private const string Catalog = "api/2.1/unity-catalog/model-services?parent=schemas/system.ai&page_size=100";
    private readonly BearerTextEndpoints _text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01",
        messagesPath: "ai-gateway/anthropic/v1/messages", responsesPath: Mlflow + "responses");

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
        var key = ConfiguredApiKey();
        if (string.IsNullOrWhiteSpace(key) || requestSettings is null && string.IsNullOrWhiteSpace(DatabricksRegistration.Workspace(config))) yield break;
        using var client = CreateClient();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        string? token = null;
        do
        {
            var body = await NativeHttp.GetAsync<JsonElement>(client, token is null ? Catalog : $"{Catalog}&page_token={Uri.EscapeDataString(token)}", Bearer(key), ct);
            foreach (var item in Array(Property(body, "model_services")))
            {
                if (String(item, "id")?.Split('/').LastOrDefault() is not { Length: > 0 } id || !seen.Add(id)) continue;
                yield return new Model { Id = id, Name = String(item, "display_name") ?? id, OwnedBy = Id,
                    Type = id.Contains("embed", StringComparison.OrdinalIgnoreCase) ? "embedding" : "language", Description = String(item, "description") };
            }
            token = String(body, "next_page_token");
        } while (!string.IsNullOrEmpty(token) && tokens.Add(token));
    }
}
