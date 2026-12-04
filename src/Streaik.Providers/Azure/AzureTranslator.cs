using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;

namespace Streaik.Providers.Azure;

internal sealed class AzureTranslator(IHttpClientFactory clients, AzureTranslatorOptions options) : IChatCompletionsProvider
{
    private const string Endpoint = "https://api.cognitive.microsofttranslator.com/";
    private const string Prefix = "translate-to-";
    private sealed record Catalog(Model[] Models, DateTimeOffset Expires);
    private volatile Catalog? catalog;

    public async Task<Model[]> ListLanguagesAsync(CancellationToken ct)
    {
        if (catalog is { } cached && cached.Expires > DateTimeOffset.UtcNow) return cached.Models;
        try
        {
            using var client = clients.CreateClient(AzureRegistration.Id);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            using var response = await client.GetAsync(Endpoint + "languages?api-version=3.0&scope=translation", timeout.Token);
            response.EnsureSuccessStatusCode();
            var data = await response.Content.ReadFromJsonAsync<Languages>(timeout.Token);
            if (data?.Translation is not { Count: > 0 } languages) return catalog?.Models ?? [];
            var models = languages.Where(entry => AzureSpeech.IsLanguageCode(entry.Key)).Select(entry => new Model
            {
                Id = Prefix + entry.Key, OwnedBy = AzureRegistration.Id, Name = "Translate to " + entry.Value.Name,
                Description = entry.Value.NativeName, Type = "language", Tags = ["translate", entry.Key]
            }).ToArray();
            catalog = new(models, DateTimeOffset.UtcNow.AddHours(12));
            return models;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or OperationCanceledException)
        {
            return catalog?.Models ?? []; // Keep already-known languages when discovery is temporarily unavailable.
        }
    }

    public async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!request.Model.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) || !AzureSpeech.IsLanguageCode(request.Model[Prefix.Length..]))
            throw new ProviderRequestException("Unknown Azure translation model.", 404);
        if (request.Tools?.Any() == true) throw new ProviderRequestException("Azure translation does not support tools.", 422);
        var user = request.Messages?.LastOrDefault(message => message.Role == "user");
        var text = user is null ? null : ChatMessageContentExtensions.ToText(user.Content);
        if (string.IsNullOrWhiteSpace(text) || text.Length > 50_000)
            throw new ProviderRequestException("Azure translation requires 1 to 50,000 text characters in the latest user message.");
        using var requestMessage = new HttpRequestMessage(HttpMethod.Post,
            Endpoint + "translate?api-version=3.0&to=" + Uri.EscapeDataString(request.Model[Prefix.Length..]))
        { Content = JsonContent.Create(new[] { new { text } }) };
        requestMessage.Headers.Add("Ocp-Apim-Subscription-Key", options.ApiKey);
        if (options.Region is { Length: > 0 } region) requestMessage.Headers.Add("Ocp-Apim-Subscription-Region", region);
        using var client = clients.CreateClient(AzureRegistration.Id);
        using var response = await client.SendAsync(requestMessage, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) throw AzureHttp.Rejected("translation", response);
        var result = await response.Content.ReadFromJsonAsync<TranslationResult[]>(ct);
        var translated = result?.FirstOrDefault()?.Translations?.FirstOrDefault()?.Text
            ?? throw new ProviderRequestException("Azure returned no text translation.", 502);
        return new()
        {
            Id = "chatcmpl_" + Guid.NewGuid().ToString("N"), Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Model = $"{AzureRegistration.Id}/{request.Model}",
            Choices = [new() { FinishReason = "stop", Message = new() { Role = "assistant", Content = translated } }]
        };
    }

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        // Translator returns one completed result. Adapt that result to the protocol's streaming envelope.
        var result = await CompleteChatAsync(request, headers, ct);
        var text = ChatMessageContentExtensions.ToText(result.Choices.Single().Message.Content) ?? string.Empty;
        yield return Chunk(new() { Role = "assistant" });
        yield return Chunk(new() { Content = text });
        yield return Chunk(new(), "stop");

        ChatCompletionUpdate Chunk(ChatCompletionDelta delta, string? finish = null) => new()
        {
            Id = result.Id, Created = result.Created, Model = result.Model, Choices = [new() { Delta = delta, FinishReason = finish }]
        };
    }

    private sealed record Languages(Dictionary<string, Language>? Translation);
    private sealed record Language(string Name, string? NativeName);
    private sealed record TranslationResult(Translation[]? Translations);
    private sealed record Translation(string? Text);
}
