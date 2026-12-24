using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.ClicheFactory;

public static class ClicheFactoryRegistration
{
    public static IServiceCollection AddClicheFactory(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ClicheFactoryProvider.Id, "https://api.clichefactory.com/");
        return services.AddProvider<ClicheFactoryProvider>(ClicheFactoryProvider.Id, "Idempotency-Key");
    }
}

internal sealed class ClicheFactoryProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IResponsesProvider, IModelListingProvider, INativeChatOptionsProvider
{
    internal const string Id = "clichefactory";
    private const string Extract = "extract", Markdown = "to-markdown";
    private const int FileLimit = 50_000_000;
    private static readonly string[] Ocr = ["ocr_provider_model", "ocr_api_key", "ocr_api_base", "ocr_max_tokens", "ocr_temperature", "ocr_num_retries"];
    private static readonly string[] Extraction = ["schema", "mode", "artifact_id", "config_id", "allow_partial", "llm_provider_model",
        "llm_api_key", "llm_api_base", "llm_max_tokens", "llm_temperature", "llm_num_retries", .. Ocr];
    private static readonly string[] Conversion = ["conversion_mode", .. Ocr];

    public bool UsesScopedChatOptions => true;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        yield return Model(Extract, "Extract");
        yield return Model(Markdown, "To Markdown");
        using var client = clients.CreateClient(Id);
        using var request = new HttpRequestMessage(HttpMethod.Get, "v1/configs");
        Authenticate(key)(request.Headers);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        // Admin/service credentials can invoke the fixed operations but have no saved configs.
        if (response.StatusCode == HttpStatusCode.BadRequest) yield break;
        await NativeHttp.EnsureSuccessAsync(response, request, client.DefaultRequestHeaders, ct, ErrorMessage);
        var catalog = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        if (Property(catalog, "configs") is not { ValueKind: JsonValueKind.Array } configs)
            throw new JsonException("Missing ClicheFactory saved configs.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var config in configs.EnumerateArray())
            if (String(config, "config_id") is { } id && IsConfig(id) && seen.Add(id))
                yield return Model(id, (String(config, "name") ?? id).Replace(key, "[redacted]", StringComparison.Ordinal));
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await foreach (var part in RunAsync(request, headers, false, ct))
            if (part is ResponseCompleted { Response: { } response }) return response;
        throw new IOException("ClicheFactory did not return a result.");
    }

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => RunAsync(request, headers, true, ct);

    private async IAsyncEnumerable<ResponseStreamPart> RunAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        bool stream, [EnumeratorCancellation] CancellationToken ct)
    {
        var model = request.Model ?? "";
        var config = IsConfig(model) ? model : null;
        var operation = config is not null ? Extract : model;
        if (operation is not (Extract or Markdown)) throw new ProviderRequestException("Unknown ClicheFactory operation.", 422);
        var choice = request.ToolChoice is JsonElement { ValueKind: JsonValueKind.String } element ? element.GetString() : request.ToolChoice as string;
        if (request.Tools?.Any() == true || request.ToolChoice is not null && choice is not ("auto" or "none"))
            throw new ProviderRequestException("ClicheFactory does not accept client tools.", 422);

        var settings = AgentResponses.Options(request, Id);
        var fields = (operation == Extract ? Extraction : Conversion)
            .Where(name => settings.TryGetValue(name, out var value) && value.ValueKind != JsonValueKind.Null)
            .ToDictionary(name => name, name => settings[name], StringComparer.Ordinal);
        if (config is not null) fields["config_id"] = JsonSerializer.SerializeToElement(config);
        if (operation == Extract && !fields.ContainsKey("schema") && request.Text is { } textOptions)
        {
            var schema = Property(Property(JsonSerializer.SerializeToElement(textOptions, ResponseJson.Default), "format"), "schema");
            if (schema.ValueKind == JsonValueKind.Object) fields["schema"] = schema;
        }

        var file = ReadFile(request);
        var key = RequiredKey(credentials, Id);
        var secrets = new[] { key, FieldString(fields, "llm_api_key"), FieldString(fields, "ocr_api_key") }
            .OfType<string>().Where(value => value.Length > 0).ToArray();
        using var client = clients.CreateClient(Id);
        using var form = file.Multipart();
        foreach (var (name, value) in fields)
            form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);
        using var outbound = new HttpRequestMessage(HttpMethod.Post, "v1/" + operation) { Content = form };
        Authenticate(key)(outbound.Headers);
        outbound.Headers.Accept.ParseAdd("application/json");
        if (operation == Extract && headers.TryGetValue("Idempotency-Key", out var idempotency))
            outbound.Headers.Add("Idempotency-Key", idempotency);
        using var upstream = await NativeHttp.SendAsync(client, outbound, ct, error => ProviderErrorText.Sanitize(ErrorMessage(error), secrets));
        var raw = await NativeHttp.ReadAsync<JsonElement>(upstream, Json, ct);
        if (raw.ValueKind != JsonValueKind.Object) throw new JsonException("Missing ClicheFactory response object.");
        var result = Redact(raw, secrets);
        var content = operation == Markdown ? String(result, "markdown") : Property(result, "result") is { ValueKind: not JsonValueKind.Undefined } data
            ? data.GetRawText() : null;
        if (content is null) throw new JsonException("ClicheFactory did not return the requested document output.");

        var wire = new AgentResponses(model, Id);
        var tool = AgentWireMetadata.Activity(Id, $"clichefactory-{Guid.NewGuid():N}", operation.Replace('-', '_'), result);
        var metadata = new { operation, status = String(result, "status"), config_id = FieldString(fields, "config_id"),
            usage = result.TryGetProperty("cost", out var cost) ? (JsonElement?)cost : null, raw = result };
        if (stream)
        {
            yield return wire.Created();
            foreach (var part in wire.Tool(tool)) yield return part;
            foreach (var part in wire.Text(content)) yield return part;
        }
        else
        {
            wire.Add(tool);
            wire.Add(wire.Message(content));
        }
        yield return wire.Finished(metadata);
    }

    private static EmbeddedAttachment ReadFile(ResponseRequest request)
    {
        var parts = request.Input?.Items?.OfType<ResponseInputMessage>().LastOrDefault(item => item.Role == ResponseRole.User)?.Content.Parts;
        var attachments = (parts ?? []).Where(part => part is not InputTextPart).ToArray();
        if (attachments.Length != 1) throw new ProviderRequestException("ClicheFactory requires one inline document per call.", 422);
        var (data, name) = attachments[0] switch
        {
            InputFilePart file => (file.FileData ?? file.FileUrl, file.Filename),
            InputImagePart image => (image.ImageUrl, null),
            _ => (null, null)
        };
        if (string.IsNullOrEmpty(data) || Uri.TryCreate(data, UriKind.Absolute, out var uri) && uri.Scheme != "data")
            throw new ProviderRequestException("ClicheFactory requires an inline document, not a remote URL or file ID.", 422);
        if (data.Length > (FileLimit + 2L) / 3 * 4 + 1024) throw new ProviderRequestException("The ClicheFactory upload is too large.", 413);
        var attachment = data.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? EmbeddedAttachment.FromDataUrl(data, name)
            : EmbeddedAttachment.FromBase64(data, name?.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) == true ? "application/pdf" : null, name);
        if (attachment.Bytes.Length > FileLimit) throw new ProviderRequestException("The ClicheFactory upload is too large.", 413);
        return attachment;
    }

    private static Action<HttpRequestHeaders> Authenticate(string key) => headers => headers.Add("X-API-KEY", key);
    private static string? ErrorMessage(JsonElement error) => String(error, "detail") ?? String(error, "message");
    private static string? FieldString(Dictionary<string, JsonElement> fields, string name)
        => fields.GetValueOrDefault(name) is { ValueKind: JsonValueKind.String } element ? element.GetString() : null;

    private static JsonElement Redact(JsonElement value, string[] secrets)
    {
        // Extraction field names are arbitrary user schema keys; only remove actual credentials.
        bool IsSecret(string text) => secrets.Any(secret => text.Contains(secret, StringComparison.Ordinal));
        return value.ValueKind switch
        {
            JsonValueKind.Object => JsonSerializer.SerializeToElement(value.EnumerateObject().Where(field => !IsSecret(field.Name))
                .ToDictionary(field => field.Name, field => Redact(field.Value, secrets), StringComparer.Ordinal)),
            JsonValueKind.Array => JsonSerializer.SerializeToElement(value.EnumerateArray().Select(item => Redact(item, secrets))),
            JsonValueKind.String when IsSecret(value.GetString()!) => JsonSerializer.SerializeToElement(secrets.Aggregate(value.GetString()!,
                (text, secret) => text.Replace(secret, "[redacted]", StringComparison.Ordinal))),
            _ => value
        };
    }
    private static Model Model(string id, string name) => new() { Id = id, Name = name, OwnedBy = "ClicheFactory", Type = "language" };
    private static bool IsConfig(string id) => id is { Length: > 4 and <= 200 } && id.StartsWith("cfg-", StringComparison.Ordinal)
        && id.Skip(4).All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}
