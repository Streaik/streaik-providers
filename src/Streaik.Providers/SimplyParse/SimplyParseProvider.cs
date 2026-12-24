using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.SimplyParse;

public static class SimplyParseProviderRegistration
{
    public static IServiceCollection AddSimplyParse(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SimplyParseProvider.Id, "https://api.simplyparse.com/dapi/v1/parser/");
        return services.AddProvider<SimplyParseProvider>(SimplyParseProvider.Id);
    }
}

internal sealed class SimplyParseProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IChatCompletionsProvider, INativeChatOptionsProvider
{
    internal const string Id = "simplyparse";
    private const string DisplayName = "SimplyParse";

    public bool UsesScopedChatOptions => true;

    public Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => NativeOcrJob.WithinRequestAsync(DisplayName, async token =>
        {
            NativeTextTask.Validate(request);
            if (!NativeOcrJob.IsPathSegment(request.Model))
                throw new ProviderRequestException("Use a configured SimplyParse parser slug as the model (simplyparse/<slug>).", 422);
            var parser = Uri.EscapeDataString(request.Model);
            var options = NativeDocumentChat.Options(request, Id, ["file", "slug"]);
            var urlOption = options.GetValueOrDefault("file_url");
            var files = NativeDocumentChat.Read(request, allowUrl: true, providerValidatesUrl: true,
                required: urlOption.ValueKind == JsonValueKind.Undefined);
            if (urlOption.ValueKind != JsonValueKind.Undefined)
            {
                if (files.Length != 0 || urlOption.ValueKind != JsonValueKind.String
                    || !Uri.TryCreate(urlOption.GetString(), UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https")
                    || url.UserInfo.Length != 0 || !url.IsWellFormedOriginalString())
                    throw new ProviderRequestException("SimplyParse requires either attachments or a valid file_url without embedded credentials.", 422);
                files = [new("document-1", null, urlOption.GetString(), null)];
            }

            var key = RequiredKey(credentials, Id);
            void Authenticate(HttpRequestHeaders destination) => destination.Authorization = new("Token", key);
            using var client = clients.CreateClient(Id);
            var results = new List<object>();
            var extracted = new List<string>();
            foreach (var file in files)
            {
                string document;
                using (var submit = new HttpRequestMessage(HttpMethod.Post, $"{parser}/parse/async") { Content = Form(file) })
                {
                    Authenticate(submit.Headers);
                    submit.Headers.Accept.ParseAdd("application/json");
                    using var response = await NativeHttp.SendAsync(client, submit, token, errorCode: ErrorCode);
                    var queued = await NativeHttp.ReadAsync<JsonElement>(response, Json, token);
                    document = NativeOcrJob.RequireReference(CheckEnvelope(queued, key, file.Url), "document_id", DisplayName);
                }

                var raw = await NativeOcrJob.PollAsync(client, $"{parser}/document/{document}", Authenticate, DisplayName, envelope =>
                {
                    var state = CheckEnvelope(envelope, key, file.Url);
                    return String(state, "status") switch
                    {
                        "pending" or "processing" => null,
                        "completed" when Property(state, "entries").ValueKind == JsonValueKind.Array => envelope,
                        "failed" => throw NativeOcrJob.Failure(HttpStatusCode.BadGateway, "SimplyParse document processing failed.", key,
                            String(state, "error") ?? ProviderErrorText.FromJson(state), sourceUrl: file.Url),
                        _ => throw new JsonException("SimplyParse did not return a valid document status or completed entries.")
                    };
                }, token, errorCode: ErrorCode);
                var safe = SafeResult(raw, key, file.Url);
                var entries = Property(Property(safe, "data"), "entries");
                extracted.Add(JsonSerializer.Serialize(Array(entries).Select(entry => Property(entry, "parsed_data") is
                    { ValueKind: not JsonValueKind.Undefined } data ? data : entry), Json));
                results.Add(new { file.Filename, file.MediaType, response = safe });
            }
            return NativeTextTask.Result(request.Model, Id, string.Join("\n\n", extracted), new { files = results });

            MultipartFormDataContent Form(NativeDocumentChat.Document file)
            {
                var form = file.Url is null
                    ? EmbeddedAttachment.FromBase64(file.Base64!, file.MediaType, file.Filename).Multipart() : new();
                try
                {
                    if (file.Url is { } url) form.Add(new StringContent(url), "file_url");
                    foreach (var field in new[] { "environment", "has_multiple_entries" })
                    {
                        if (!options.TryGetValue(field, out var value) || value.ValueKind == JsonValueKind.Null) continue;
                        var text = value.ValueKind == JsonValueKind.String ? value.GetString()!
                            : field == "has_multiple_entries" && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetRawText()
                            : throw new ProviderRequestException($"SimplyParse {field} must be a string.", 422);
                        form.Add(new StringContent(text), field);
                    }
                    return form;
                }
                catch { form.Dispose(); throw; }
            }
        }, ct);

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        yield return NativeTextTask.Completed(await CompleteChatAsync(request, headers, ct));
    }

    private static string? ErrorCode(JsonElement envelope) => String(envelope, "code");

    private static JsonElement CheckEnvelope(JsonElement envelope, string key, string? url)
    {
        var code = ErrorCode(envelope);
        if (String(envelope, "status") == "error")
            throw NativeOcrJob.Failure(code switch
            {
                "parser_not_found" or "document_not_found" => HttpStatusCode.NotFound,
                "insufficient_balance" => HttpStatusCode.PaymentRequired,
                "currency_mismatch" => HttpStatusCode.BadRequest,
                "file_not_found" => HttpStatusCode.UnprocessableEntity,
                _ when code?.StartsWith("doc:", StringComparison.Ordinal) == true => HttpStatusCode.UnprocessableEntity,
                _ => HttpStatusCode.BadGateway
            }, "SimplyParse rejected the document.", key, ProviderErrorText.FromJson(envelope), code, url);
        if (String(envelope, "status") != "success" || Property(envelope, "data") is not { ValueKind: JsonValueKind.Object } data)
            throw new JsonException("SimplyParse did not return a valid result envelope.");
        return data;
    }
}
