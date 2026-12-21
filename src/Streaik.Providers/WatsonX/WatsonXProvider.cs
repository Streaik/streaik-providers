using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class WatsonXServiceCollectionExtensions
{
    public static IServiceCollection AddWatsonX(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, WatsonXProvider.Id, (sp, client) =>
        {
            if (sp.RequestSetting(WatsonXProvider.Id, "Region")?.ToLowerInvariant() is { } region)
            {
                if (region is not ("us-south" or "eu-de" or "eu-gb" or "jp-tok" or "au-syd" or "ca-tor"))
                    throw new ProviderRequestException("Select a supported watsonx Region.");
                client.BaseAddress = new Uri($"https://{region}.ml.cloud.ibm.com/");
                return;
            }
            var endpoint = sp.GetRequiredService<IConfiguration>()["Providers:watsonx:Endpoint"]?.Trim();
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
                || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
                throw new ProviderRequestException("Configure a watsonx HTTPS regional endpoint.", 503);
            client.BaseAddress = new Uri(uri.AbsoluteUri.TrimEnd('/') + "/");
        });
        ProviderServiceCollectionExtensions.AddClient(services, WatsonXProvider.IamClient, "https://iam.cloud.ibm.com/");
        return services.AddProvider<WatsonXProvider>(WatsonXProvider.Id);
    }
}

internal sealed class WatsonXProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IChatCompletionsProvider, IModelListingProvider, INativeChatOptionsProvider
{
    internal const string Id = "watsonx";
    internal const string IamClient = "watsonx-iam";
    private const string Version = "2024-05-31";
    private const string CatalogPath = "ml/v1/foundation_model_specs?version=" + Version + "&filters=function_text_chat&limit=200";

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var origin = client.BaseAddress!;
        var page = new Uri(origin, CatalogPath);
        var auth = NativeHttp.Bearer(await TokenAsync(key, ct));
        var visited = new HashSet<Uri>();
        var models = new HashSet<string>(StringComparer.Ordinal);
        while (visited.Add(page))
        {
            if (visited.Count > 100) throw new JsonException("watsonx model discovery exceeded the page limit.");
            var result = await NativeHttp.GetAsync<JsonElement>(client, page.AbsoluteUri, auth, ct);
            foreach (var item in Array(Property(result, "resources")))
                if (String(item, "model_id") is { Length: > 0 } model && models.Add(model))
                    yield return new Model { Id = model, Name = String(item, "label") ?? model, Type = "language",
                        OwnedBy = String(item, "provider") ?? Id,
                        Description = String(item, "short_description") ?? String(item, "long_description") };

            if (String(Property(result, "next"), "href") is not { Length: > 0 } href) yield break;
            if (!Uri.TryCreate(page, href, out var next) || next.Scheme != origin.Scheme || next.IdnHost != origin.IdnHost
                || next.Port != origin.Port || next.UserInfo.Length > 0 || next.Fragment.Length > 0)
                throw new JsonException("watsonx model discovery returned a page outside the configured endpoint.");
            page = next;
        }
    }

    public async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        var body = Payload(request);
        var auth = NativeHttp.Bearer(await TokenAsync(RequiredKey(credentials, Id), ct));
        var result = await NativeHttp.PostAsync<Dictionary<string, JsonElement>, ChatCompletion>(client,
            "ml/v1/text/chat?version=" + Version, body, auth, headers, Json, ct);
        result.Model = NativeModel(result.AdditionalProperties, request.Model);
        return result;
    }

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        var body = Payload(request);
        var auth = NativeHttp.Bearer(await TokenAsync(RequiredKey(credentials, Id), ct));
        var finished = false;
        await foreach (var part in NativeHttp.StreamAsync<Dictionary<string, JsonElement>, ChatCompletionUpdate>(client,
            "ml/v1/text/chat_stream?version=" + Version, body, auth, headers, Json,
            part => part.AdditionalProperties?.ContainsKey("error") == true, ct, () => finished))
        {
            if (part.AdditionalProperties?.ContainsKey("error") == true) throw new IOException("watsonx returned a chat stream error.");
            part.Model = NativeModel(part.AdditionalProperties, request.Model);
            finished |= part.Choices?.Any(choice => choice.FinishReason is { Length: > 0 }) == true;
            yield return part;
        }
    }

    private static string NativeModel(Dictionary<string, JsonElement>? metadata, string requested)
        => metadata?.GetValueOrDefault("model_id") is { ValueKind: JsonValueKind.String } model && model.GetString() is { Length: > 0 } id
            ? id : requested;

    private static Dictionary<string, JsonElement> Payload(ChatCompletionOptions request)
    {
        var payload = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true);
        foreach (var field in payload.Keys.Where(key => key.Equals("model", StringComparison.OrdinalIgnoreCase)
            || key.Equals("model_id", StringComparison.OrdinalIgnoreCase) || key.Equals("stream", StringComparison.OrdinalIgnoreCase)
            || key.Equals("store", StringComparison.OrdinalIgnoreCase) || key.Equals("stream_options", StringComparison.OrdinalIgnoreCase)
            || key.Equals("endpoint", StringComparison.OrdinalIgnoreCase)).ToArray()) payload.Remove(field);
        NativeMediaOptions.Set(payload, "model_id", request.Model);
        return payload;
    }

    private async Task<string> TokenAsync(string key, CancellationToken ct)
    {
        using var client = clients.CreateClient(IamClient);
        using var request = new HttpRequestMessage(HttpMethod.Post, "identity/token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "urn:ibm:params:oauth:grant-type:apikey", ["apikey"] = key
            })
        };
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        // The IAM error body may echo the form credential, so do not surface it.
        response.EnsureSuccessStatusCode();
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        return String(raw, "access_token") is { } token && !string.IsNullOrWhiteSpace(token)
            ? token : throw new JsonException("IBM IAM did not return an access token.");
    }
}
