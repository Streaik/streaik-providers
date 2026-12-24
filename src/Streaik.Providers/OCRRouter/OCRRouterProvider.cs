using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.OCRRouter;

public static class OCRRouterProviderRegistration
{
    public static IServiceCollection AddOCRRouter(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, OCRRouterProvider.Id, "https://api.ocrrouter.ai/v1/");
        return services.AddProvider<OCRRouterProvider>(OCRRouterProvider.Id);
    }
}

internal sealed class OCRRouterProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IChatCompletionsProvider, INativeChatOptionsProvider
{
    internal const string Id = "ocrrouter";
    private static readonly string[] SourceFields = ["file_url", "file_base64", "file_id"];

    public bool UsesScopedChatOptions => true;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        yield return new() { Id = "auto", Name = "OCRRouter Auto", OwnedBy = Id, Type = "language" };
        using var client = clients.CreateClient(Id);
        var catalog = await NativeHttp.GetAsync<JsonElement>(client, "models", static _ => { }, ct);
        if (Property(catalog, "data") is not { ValueKind: JsonValueKind.Array } models)
            throw new JsonException("OCRRouter did not return its model catalog.");
        var seen = new HashSet<string>(StringComparer.Ordinal) { "auto" };
        foreach (var model in models.EnumerateArray())
            if (Property(model, "available").ValueKind == JsonValueKind.True && String(model, "id") is { Length: > 0 } id && seen.Add(id))
                yield return new() { Id = id, Name = String(model, "name") ?? id, Description = String(model, "description"),
                    OwnedBy = String(model, "provider") ?? Id, Type = "language" };
    }

    public Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => NativeOcrJob.WithinRequestAsync("OCRRouter", async token =>
        {
            NativeTextTask.Validate(request);
            var options = NativeDocumentChat.Options(request, Id, ["async", "callback_url", "webhook_url"]);
            var explicitSources = options.Where(pair => SourceFields.Contains(pair.Key, StringComparer.OrdinalIgnoreCase)).ToArray();
            if (explicitSources.Length > 1 || explicitSources.Any(pair => pair.Value.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(pair.Value.GetString())))
                throw new ProviderRequestException("OCRRouter accepts exactly one non-empty file_url, file_base64 or file_id.", 422);
            var files = NativeDocumentChat.Read(request, allowUrl: true, providerValidatesUrl: true, required: explicitSources.Length == 0);
            if (explicitSources.Length != 0 && files.Length != 0)
                throw new ProviderRequestException("Provide an OCRRouter file option or attachments, not both.", 422);

            Set(options, "model", request.Model);
            if (!options.Keys.Any(name => name.Equals("format", StringComparison.OrdinalIgnoreCase))) Set(options, "format", "markdown");
            var key = RequiredKey(credentials, Id);
            var auth = NativeHttp.Bearer(key);
            using var client = clients.CreateClient(Id);
            var results = new List<object>();
            var texts = new List<string>();
            if (explicitSources is [var source])
            {
                options.Remove(source.Key);
                var name = source.Key.ToLowerInvariant();
                var value = source.Value.GetString()!;
                if (name == "file_url" && (!Uri.TryCreate(value, UriKind.Absolute, out var url)
                    || url.Scheme is not ("http" or "https") || url.UserInfo.Length != 0 || !url.IsWellFormedOriginalString()))
                    throw new ProviderRequestException("OCRRouter requires an HTTP or HTTPS file URL without embedded credentials.", 422);
                Set(options, name, value);
                await RecognizeAsync(options, StringOption(options, "filename"), null, name == "file_url" ? value : null);
            }
            foreach (var file in files)
            {
                var payload = new Dictionary<string, JsonElement>(options, StringComparer.Ordinal);
                if (!payload.Keys.Any(name => name.Equals("filename", StringComparison.OrdinalIgnoreCase))) Set(payload, "filename", file.Filename);
                if (file.Url is { } url) Set(payload, "file_url", url);
                else Set(payload, "file_base64", $"data:{file.MediaType};base64,{file.Base64}");
                await RecognizeAsync(payload, file.Filename, file.MediaType, file.Url);
            }
            return NativeTextTask.Result(request.Model, Id, string.Join("\n\n", texts), new { files = results });

            async Task RecognizeAsync(Dictionary<string, JsonElement> payload, string? filename, string? mediaType, string? url)
            {
                using var outbound = NativeHttp.Post("ocr", payload, auth, headers, Json, "application/json");
                using var response = await NativeHttp.SendAsync(client, outbound, token, errorCode: raw => String(Property(raw, "error"), "code"));
                var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, token);
                var safe = SafeResult(raw, key, url);
                var pages = Property(safe, "pages");
                var text = String(safe, "markdown") ?? (pages.ValueKind == JsonValueKind.Array
                    ? String(safe, "format") == "json" || !Array(pages).Any(page => String(page, "markdown") is not null)
                        ? pages.GetRawText() : string.Join("\n\n", Array(pages).Select(page => String(page, "markdown") ?? ""))
                    : throw new JsonException("OCRRouter did not return a completed OCR result."));
                texts.Add(text);
                results.Add(new { filename, mediaType, response = safe });
            }
        }, ct);

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        yield return NativeTextTask.Completed(await CompleteChatAsync(request, headers, ct));
    }
}
