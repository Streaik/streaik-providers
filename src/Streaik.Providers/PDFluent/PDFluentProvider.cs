using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.PDFluent;

public static class PDFluentProviderRegistration
{
    public static IServiceCollection AddPDFluent(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, PDFluentProvider.Id, "https://api.pdfluent.com/");
        return services.AddProvider<PDFluentProvider>(PDFluentProvider.Id);
    }
}

internal sealed class PDFluentProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IChatCompletionsProvider, INativeChatOptionsProvider
{
    internal const string Id = "pdfluent";
    public bool UsesScopedChatOptions => true;

    public async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        NativeTextTask.Validate(request);
        if (request.Model != "extract") throw new ProviderRequestException("Use pdfluent/extract for PDF extraction.", 422);
        var options = NativeDocumentChat.Options(request, Id, ["file", "output"]);
        var useUs = false;
        if (options.Remove("region", out var region))
        {
            if (region.ValueKind != JsonValueKind.String || region.GetString() is not ("eu" or "us"))
                throw new ProviderRequestException("PDFluent region must be eu or us.", 422);
            useUs = region.GetString() == "us";
        }
        var structured = options.ContainsKey("schema");
        if (structured && options["schema"].ValueKind != JsonValueKind.Object)
            throw new ProviderRequestException("PDFluent schema must be a JSON Schema object.", 422);

        var files = NativeDocumentChat.Read(request, allowUrl: false);
        if (files.Any(file => file.MediaType is not ("application/pdf" or "application/octet-stream")))
            throw new ProviderRequestException("PDFluent extraction requires PDF attachments.", 422);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var results = new List<object>();
        var extracted = new List<string>();
        var mediaType = structured ? "application/json" : "text/markdown";
        foreach (var file in files)
        {
            using var form = EmbeddedAttachment.FromBase64(file.Base64!, "application/pdf", file.Filename).Multipart();
            if (options.Count != 0) form.Add(new StringContent(JsonSerializer.Serialize(options, Json), Encoding.UTF8, "application/json"), "options");
            using var outbound = new HttpRequestMessage(HttpMethod.Post, structured ? "v1/extract/schema" : "v1/extract/markdown") { Content = form };
            outbound.Headers.Add("x-api-key", key);
            if (useUs) outbound.Headers.Add("PDFluent-Data-Region", "us");
            outbound.Headers.Accept.ParseAdd(mediaType);
            using var upstream = await NativeHttp.SendAsync(client, outbound, ct, errorCode: error => String(Property(error, "error"), "code"));
            if (upstream.Content.Headers.ContentType?.MediaType != mediaType) throw new JsonException("Unexpected PDFluent extraction content type.");
            var raw = structured ? await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct)
                : JsonSerializer.SerializeToElement(await upstream.Content.ReadAsStringAsync(ct));
            if (structured && raw.ValueKind != JsonValueKind.Object) throw new JsonException("PDFluent did not return an object.");
            extracted.Add(structured ? raw.GetRawText() : raw.GetString()!);
            var result = new Dictionary<string, object> { [structured ? "data" : "markdown"] = raw };
            foreach (var name in new[] { "x-pdfluent-credits", "x-pdfluent-pages" })
                if (upstream.Headers.TryGetValues(name, out var values)
                    && long.TryParse(values.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var value))
                    result[name] = value;
            results.Add(new { file.Filename, file.MediaType, response = result });
        }
        return NativeTextTask.Result(request.Model, Id, string.Join("\n\n", extracted), new { files = results });
    }

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        yield return NativeTextTask.Completed(await CompleteChatAsync(request, headers, ct));
    }
}
