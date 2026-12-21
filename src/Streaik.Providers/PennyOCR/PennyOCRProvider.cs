using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.PennyOCR;

public static class PennyOCRProviderRegistration
{
    public static IServiceCollection AddPennyOCR(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, PennyOCRProvider.Id, "https://api.pennyocr.com/v1/");
        return services.AddProvider<PennyOCRProvider>(PennyOCRProvider.Id);
    }
}

internal sealed class PennyOCRProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IChatCompletionsProvider, INativeChatOptionsProvider
{
    internal const string Id = "pennyocr";
    private const string Markdown = "pennyocr-markdown", Text = "pennyocr-text";

    public bool UsesScopedChatOptions => true;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        ct.ThrowIfCancellationRequested();
        yield return new() { Id = Markdown, Name = "PennyOCR Markdown", Type = "language", OwnedBy = Id };
        yield return new() { Id = Text, Name = "PennyOCR Text", Type = "language", OwnedBy = Id };
    }

    public async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        NativeTextTask.Validate(request);
        var format = request.Model switch
        {
            Markdown => "markdown",
            Text => "text",
            _ => throw new ProviderRequestException("Unknown PennyOCR model.", 422)
        };
        var files = NativeDocumentChat.Read(request, allowUrl: true, providerValidatesUrl: true);
        var options = NativeDocumentChat.Options(request, Id, ["url", "file"]);
        foreach (var name in options.Keys.Where(name => name.Equals("format", StringComparison.OrdinalIgnoreCase)).ToArray())
            if (options.Remove(name, out var supplied) && supplied.ValueKind != JsonValueKind.Null
                && !(supplied.ValueKind == JsonValueKind.String && supplied.ValueEquals(format)))
                throw new ProviderRequestException("The selected PennyOCR model determines the output format.", 422);
        if (options.Count != 0 && files.Any(file => file.Url is null))
            throw new ProviderRequestException("PennyOCR accepts additional OCR options only for linked documents.", 422);
        Set(options, "format", format);

        var key = RequiredKey(credentials, Id);
        var auth = NativeHttp.Bearer(key);
        using var client = clients.CreateClient(Id);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        var results = new List<object>();
        var texts = new List<string>();
        try
        {
            foreach (var file in files)
            {
                using var outbound = file.Url is { } url ? Linked(url) : Multipart(file);
                using var response = await NativeHttp.SendAsync(client, outbound, deadline.Token);
                var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, deadline.Token);
                var safe = SafeResult(raw, key, file.Url);
                texts.Add(String(safe, "text") ?? throw new JsonException("PennyOCR did not return document text."));
                results.Add(new { file.Filename, file.MediaType, response = safe });
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException("PennyOCR did not finish within the request budget.");
        }
        return NativeTextTask.Result(request.Model, Id, string.Join("\n\n", texts), new { files = results });

        HttpRequestMessage Linked(string url)
        {
            Set(options, "url", url);
            return NativeHttp.Post("ocr/url", options, auth, headers, Json, "application/json");
        }

        HttpRequestMessage Multipart(NativeDocumentChat.Document file)
        {
            var content = EmbeddedAttachment.FromBase64(file.Base64!, file.MediaType, file.Filename).Multipart();
            var message = new HttpRequestMessage(HttpMethod.Post, $"ocr?format={format}") { Content = content };
            auth(message.Headers);
            message.Headers.Accept.ParseAdd("application/json");
            NativeHttp.ApplyHeaders(message, headers);
            return message;
        }
    }

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        yield return NativeTextTask.Completed(await CompleteChatAsync(request, headers, ct));
    }
}
