using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.TheParserCompany;

public static class TheParserCompanyProviderRegistration
{
    public static IServiceCollection AddTheParserCompany(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, TheParserCompanyProvider.Id, "https://ocr.parser.company/ocr/v1/");
        return services.AddProvider<TheParserCompanyProvider>(TheParserCompanyProvider.Id, "Idempotency-Key");
    }
}

internal sealed class TheParserCompanyProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IChatCompletionsProvider, INativeChatOptionsProvider
{
    internal const string Id = "theparsercompany";
    private const string ModelId = "ocr", DisplayName = "The Parser Company", Idempotency = "Idempotency-Key";

    public bool UsesScopedChatOptions => true;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        ct.ThrowIfCancellationRequested();
        yield return new() { Id = ModelId, Name = DisplayName + " OCR", OwnedBy = Id, Type = "language" };
    }

    public Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => NativeOcrJob.WithinRequestAsync(DisplayName, async token =>
        {
            NativeTextTask.Validate(request);
            if (request.Model != ModelId) throw new ProviderRequestException("Unknown The Parser Company model.", 422);
            var files = NativeDocumentChat.Read(request, allowUrl: false);
            var options = NativeDocumentChat.Options(request, Id, ["file", "callback_url"], "max_tokens");
            var maxTokens = request.MaxCompletionTokens ?? request.MaxTokens;
            if (options.GetValueOrDefault("max_tokens") is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } limit)
                maxTokens = limit.ValueKind == JsonValueKind.Number && limit.TryGetInt32(out var number)
                    ? number : throw new ProviderRequestException("The Parser Company max_tokens must be an integer.", 422);
            if (maxTokens is < 1 or > 32768)
                throw new ProviderRequestException("The Parser Company max_tokens must be between 1 and 32768.", 422);

            var idempotencyKey = headers.GetValueOrDefault(Idempotency);
            if (idempotencyKey is not null && (files.Length != 1 || idempotencyKey.Length is 0 or > 255 || idempotencyKey.Any(char.IsControl)))
                throw new ProviderRequestException("The Parser Company Idempotency-Key must identify one document and be at most 255 characters.", 422);

            var key = RequiredKey(credentials, Id);
            void Authenticate(HttpRequestHeaders destination) => destination.Add("X-API-Key", key);
            using var client = clients.CreateClient(Id);
            var results = new List<object>();
            var markdown = new List<string>();
            foreach (var file in files)
            {
                string jobId;
                using (var submit = new HttpRequestMessage(HttpMethod.Post, "async/upload")
                       { Content = EmbeddedAttachment.FromBase64(file.Base64!, file.MediaType, file.Filename).Multipart() })
                {
                    if (maxTokens is { } ceiling)
                        ((MultipartFormDataContent)submit.Content).Add(new StringContent(ceiling.ToString(CultureInfo.InvariantCulture)), "max_tokens");
                    Authenticate(submit.Headers);
                    if (idempotencyKey is not null) submit.Headers.Add(Idempotency, idempotencyKey);
                    submit.Headers.Accept.ParseAdd("application/json");
                    using var response = await NativeHttp.SendAsync(client, submit, token, allowPlainText: true);
                    var accepted = await NativeHttp.ReadAsync<JsonElement>(response, Json, token);
                    jobId = NativeOcrJob.RequireReference(accepted, "job_id", DisplayName);
                }

                await NativeOcrJob.PollAsync(client, $"{jobId}/status", Authenticate, DisplayName, state => String(state, "status") switch
                {
                    "queued" or "preprocessing" or "processing" or "scoring" or "billing_pending" or "judging" => null,
                    "completed" => state,
                    "failed" => throw NativeOcrJob.Failure(HttpStatusCode.BadGateway, DisplayName + " OCR job failed.", key,
                        String(state, "error") ?? ProviderErrorText.FromJson(state)),
                    _ => throw new JsonException("The Parser Company returned an unknown OCR job status.")
                }, token, retryNotReady: true, plainTextErrors: true);
                var raw = await NativeOcrJob.PollAsync(client, $"{jobId}/result", Authenticate, DisplayName,
                    result => Property(result, "pages").ValueKind == JsonValueKind.Array ? result
                        : throw new JsonException("The Parser Company did not return completed pages."), token, retryNotReady: true, plainTextErrors: true);
                var safe = SafeResult(raw, key);
                markdown.AddRange(Array(Property(safe, "pages")).Select(page => String(page, "markdown")
                    ?? string.Join("\n\n", Array(Property(page, "blocks")).Select(block => String(block, "text")).OfType<string>())));
                results.Add(new { file.Filename, file.MediaType, response = safe });
            }
            return NativeTextTask.Result(request.Model, Id, string.Join("\n\n", markdown), new { files = results });
        }, ct);

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        yield return NativeTextTask.Completed(await CompleteChatAsync(request, headers, ct));
    }
}
