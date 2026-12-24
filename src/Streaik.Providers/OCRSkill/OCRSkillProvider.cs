using System.Buffers.Text;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.OCRSkill;

public static class OCRSkillProviderRegistration
{
    public static IServiceCollection AddOCRSkill(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, OCRSkillProvider.Id, "https://api.ocrskill.com/");
        return services.AddProvider<OCRSkillProvider>(OCRSkillProvider.Id);
    }
}

internal sealed class OCRSkillProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IChatCompletionsProvider, INativeChatOptionsProvider
{
    internal const string Id = "ocrskill";
    private const string ModelId = "ocr";
    private const int MaxFileBytes = 20 * 1024 * 1024;
    private static readonly HashSet<string> MediaTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/png", "image/jpeg", "image/webp", "image/gif", "image/bmp", "image/tiff", "application/pdf", "application/msword",
        "application/vnd.openxmlformats-officedocument.wordprocessingml.document", "application/vnd.ms-excel",
        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "application/vnd.ms-powerpoint",
        "application/vnd.openxmlformats-officedocument.presentationml.presentation", "application/vnd.oasis.opendocument.text",
        "application/vnd.oasis.opendocument.spreadsheet", "application/vnd.oasis.opendocument.presentation", "application/rtf", "text/rtf", "text/csv"
    };

    public bool UsesScopedChatOptions => true;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        ct.ThrowIfCancellationRequested();
        if (!string.IsNullOrWhiteSpace(credentials.GetApiKey(Id)))
            yield return new() { Id = ModelId, Name = "OCRSkill OCR", OwnedBy = Id, Type = "language",
                Description = "Document and image OCR. Returns Markdown or JSON for supported structured fields." };
    }

    public async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!string.Equals(request.Model, ModelId, StringComparison.OrdinalIgnoreCase))
            throw new ProviderRequestException("Select ocrskill/ocr.", 422);
        if (request.Tools?.Any() == true || request.Functions?.Any() == true || request.FunctionCall is not null || request.NumberOfChoices is > 1
            || request.Messages.Any(message => message.Role is not ("user" or "assistant" or "system" or "developer")))
            throw new ProviderRequestException("OCRSkill does not accept tool calls or multiple choices.", 422);

        var (structured, fields) = OutputMode(request);
        var path = !structured ? "ocr" : fields is null ? "ocr.json" : $"ocr.json?fields={Uri.EscapeDataString(fields)}";
        var docs = NativeDocumentChat.Read(request, allowUrl: true, providerValidatesUrl: true);
        foreach (var doc in docs)
        {
            if (doc.Url is not null) continue;
            if (doc.MediaType is null || !MediaTypes.Contains(doc.MediaType))
                throw new ProviderRequestException("OCRSkill requires a supported document or image MIME type in the data URL.", 422);
            if (!Base64.IsValid(doc.Base64, out var length) || length > MaxFileBytes)
                throw new ProviderRequestException("OCRSkill documents must not exceed 20 MB.", 413);
        }

        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var files = new List<object>(docs.Length);
        var texts = new List<string>(docs.Length);
        foreach (var doc in docs)
        {
            ct.ThrowIfCancellationRequested();
            // Only OCRSkill fetches caller-provided document URLs.
            using var content = doc.Url is { } url ? (HttpContent)JsonContent.Create(new { document_url = url }, options: Json)
                : new ByteArrayContent(Convert.FromBase64String(doc.Base64!)) { Headers = { ContentType = new MediaTypeHeaderValue(doc.MediaType!) } };
            using var response = await SendAsync(client, HttpMethod.Post, path, content, "Bearer", key, headers, ct);
            JsonElement? raw = null;
            string text;
            if (structured || doc.Url is not null)
            {
                raw = NativeMediaOptions.SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key, doc.Url);
                if (raw.Value.ValueKind != JsonValueKind.Object) throw new JsonException("OCRSkill returned an invalid OCR result.");
                text = structured ? raw.Value.GetRawText() : Markdown(raw.Value);
            }
            else
            {
                text = await response.Content.ReadAsStringAsync(ct);
                if (text == key || key.Length >= 8) text = text.Replace(key, "[redacted]", StringComparison.Ordinal);
            }
            var safeHeaders = NativeMediaOptions.SafeResult(JsonSerializer.SerializeToElement(NativeHttp.SafeResponseMetadataHeaders(response), Json), key, doc.Url);
            files.Add(new { doc.Filename, doc.MediaType, fileIndex = files.Count, response = raw, headers = safeHeaders });
            texts.Add(text);
        }
        return NativeTextTask.Result(request.Model, Id, string.Join("\n\n", texts), new
        {
            fileCount = files.Count, outputFormat = structured ? "json" : "markdown", fields, files
        });
    }

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        // The upstream is buffered; downstream streaming must never repeat an OCR submission.
        yield return NativeTextTask.Completed(await CompleteChatAsync(request, headers, ct));
    }

    private static string Markdown(JsonElement raw)
    {
        if (Property(raw, "pages") is not { ValueKind: JsonValueKind.Array } pages)
            throw new JsonException("OCRSkill did not return document pages.");
        return string.Join("\n\n", pages.EnumerateArray().Select(page => String(page, "markdown")
            ?? throw new JsonException("OCRSkill did not return Markdown for a document page.")));
    }

    private static (bool Structured, string? Fields) OutputMode(ChatCompletionOptions request)
    {
        if (request.ResponseFormat is { } format)
        {
            var wire = JsonSerializer.SerializeToElement(format, Json);
            return String(wire, "type") switch
            {
                "text" => (false, null),
                "json_object" => (true, null),
                "json_schema" => (true, SchemaFields(Property(Property(wire, "json_schema"), "schema"))),
                _ => throw new ProviderRequestException("OCRSkill supports text, json_object, and json_schema output.", 422)
            };
        }
        var options = NativeDocumentChat.Options(request, Id, ["document_url"]);
        if (options.Count == 0) return (false, null);
        if (options.Count != 1 || !options.TryGetValue("fields", out var fields) || fields.ValueKind != JsonValueKind.String)
            throw new ProviderRequestException("OCRSkill options support only a comma-separated fields string.", 422);

        var entries = fields.GetString()!.Split(',', StringSplitOptions.TrimEntries);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var name = entry.EndsWith('?') ? entry[..^1] : entry;
            if (!FieldTypes.ContainsKey(name) || !seen.Add(name))
                throw new ProviderRequestException("OCRSkill fields must be supported, nonempty, and unique.", 422);
        }
        return (true, string.Join(',', entries));
    }

    private static string SchemaFields(JsonElement schema)
    {
        if (String(schema, "type") != "object" || Property(schema, "properties") is not { ValueKind: JsonValueKind.Object } props)
            throw new ProviderRequestException("OCRSkill requires an object schema with supported top-level properties.", 422);

        var required = new HashSet<string>(StringComparer.Ordinal);
        var requiredField = Property(schema, "required");
        if (requiredField.ValueKind != JsonValueKind.Undefined && (requiredField.ValueKind != JsonValueKind.Array ||
            requiredField.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String || !required.Add(item.GetString()!))))
            throw new ProviderRequestException("OCRSkill requires unique string names in the schema's required array.", 422);

        var fields = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in props.EnumerateObject())
        {
            if (!seen.Add(field.Name) || !FieldTypes.TryGetValue(field.Name, out var expected))
                throw new ProviderRequestException("OCRSkill supports only unique documented fields in a schema.", 422);
            var type = Property(field.Value, "type");
            var types = type.ValueKind == JsonValueKind.Array ? type.EnumerateArray().ToArray() : [type];
            var expectedType = expected == "date" ? "string" : expected;
            var format = Property(field.Value, "format");
            if (!types.Any(item => item.ValueKind == JsonValueKind.String && item.ValueEquals(expectedType))
                || types.Any(item => item.ValueKind != JsonValueKind.String || !(item.ValueEquals(expectedType) || item.ValueEquals("null")))
                || expected == "date" && format.ValueKind != JsonValueKind.Undefined && (format.ValueKind != JsonValueKind.String || !format.ValueEquals("date")))
                throw new ProviderRequestException($"OCRSkill schema field '{field.Name}' must use the documented {expected} type.", 422);
            fields.Add(required.Remove(field.Name) ? field.Name : field.Name + "?");
        }
        if (fields.Count == 0 || required.Count != 0)
            throw new ProviderRequestException("OCRSkill schemas must define at least one field and all required fields.", 422);
        return string.Join(',', fields);
    }

    private static readonly Dictionary<string, string> FieldTypes = BuildFieldTypes();

    private static Dictionary<string, string> BuildFieldTypes()
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal) { ["total_amount"] = "number" };
        Add("string", """
            last_name first_name sex_gender street_name street_number address_rest town_or_city county judet region country nationality cnp
            id_card_series_number id_card_issuer id_card_birth_place certificate_id license_plate holder_last_name holder_company
            holder_first_name holder_full_address owner_last_name owner_company owner_first_name owner_full_address vehicle_brand vehicle_model
            vehicle_commercial_summary vehicle_identification_number max_technical_weight vehicle_mass vehicle_category type_approval_number
            engine_capacity engine_power fuel_type power_to_weight_ratio vehicle_color seats standing_places vehicle_identification_series
            certificate_issuer company_name buyer_name seller_name title sub_title article_abstract article_body article_tags tags concise_summary
            event_name event_venue event_dates thumbnail_hook_text video_title video_channel video_length_str date_posted_str
            """);
        Add("date", """
            birthdate expiration_date issue_date first_registration_date registration_valid_until registration_date certificate_issue_date
            last_itp_date invoice_date receipt_date publish_date event_date
            """);
        return fields;

        void Add(string type, string names)
        {
            foreach (var name in names.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)) fields.Add(name, type);
        }
    }
}
