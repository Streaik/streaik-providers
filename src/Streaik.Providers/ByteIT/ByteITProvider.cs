using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.ByteIT;

public static class ByteITRegistration
{
    public static IServiceCollection AddByteIT(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ByteITProvider.Id, "https://byteit.ai/v1/jobs/");
        PublicMediaDelivery.AddClient(services, ByteITProvider.Documents);
        return services.AddProvider<ByteITProvider>(ByteITProvider.Id);
    }
}

internal sealed partial class ByteITProvider(IHttpClientFactory clients, IProviderCredentials credentials) : IModelListingProvider
{
    internal const string Id = "byteit";
    internal const string Documents = "byteit-documents";
    private const int Limit = 50 * 1024 * 1024;
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "messages", "input", "stream", "store", "tools", "tool_choice", "response_format" };
    private static readonly HashSet<string> ConnectorSecrets = new(StringComparer.OrdinalIgnoreCase)
        { "input_connection_data", "output_connection_data", "access_key", "secret_key", "aws_access_key_id", "aws_secret_access_key",
          "aws_session_token", "accessKeyId", "secretAccessKey", "sessionToken", "authorization", "api_key", "x-api-key", "credentials" };
    private static readonly (string Model, string Title, string Description)[] Models =
    [
        ("parse", "Parse", "Document OCR and parsing to Markdown, text, HTML, JSON or Excel ZIP."),
        ("extract", "Extract", "Schema-based extraction from documents or an existing parse job."),
        ("classification", "Classification", "Classify and split documents using native classes or system defaults."),
        ("custom", "Custom", "Account-enabled custom processing with an optional schema and prompt.")
    ];

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id))) yield break;
        await Task.CompletedTask;
        foreach (var (model, title, description) in Models)
        {
            ct.ThrowIfCancellationRequested();
            yield return new() { Id = model, Name = "ByteIT " + title, Description = description, OwnedBy = "ByteIT", Type = "language" };
        }
    }

    private async Task<DocumentResult> ProcessAsync(string model, JsonElement request, JsonElement user, JsonElement format, string? fallbackPrompt, CancellationToken ct)
    {
        if (!Models.Any(entry => entry.Model == model)) throw new ProviderRequestException("Unsupported ByteIT document model.");
        var key = RequiredKey(credentials, Id);
        if (Array(Property(request, "tools")).Any() || Array(Property(request, "functions")).Any()
            || Property(request, "tool_choice").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)
            || Property(request, "function_call").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            throw new ProviderRequestException("ByteIT document jobs do not support tools.", 422);

        var metadata = Property(request, Id);
        var native = NativeMediaOptions.ReadScoped(Id, metadata.ValueKind == JsonValueKind.Undefined ? null
            : new Dictionary<string, JsonElement> { [Id] = metadata }, Controls);
        var options = new JsonObject();
        foreach (var (name, value) in native) options[name] = Copy(value);
        switch (String(format, "type"))
        {
            case null or "text": break;
            case "json_object": options.TryAdd("output_format", JsonValue.Create("json")); break;
            case "json_schema":
                var schema = Property(Property(format, "json_schema"), "schema");
                if (schema.ValueKind == JsonValueKind.Undefined) schema = Property(format, "schema");
                if (schema.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("ByteIT requires a JSON schema object.");
                options["schema"] = Copy(schema);
                break;
            default: throw new ProviderRequestException("ByteIT supports text, json_object, and json_schema formats.");
        }
        if (Flag(options, "queue_for_batch")) throw new ProviderRequestException("ByteIT buffered jobs do not support queue_for_batch.", 422);
        if ((options.ContainsKey("schema") || model == "extract") && options["schema"] is not JsonObject)
            throw new ProviderRequestException("ByteIT extraction requires a JSON schema object.");
        if (model == "classification" && options.ContainsKey("schema")) throw new ProviderRequestException("ByteIT classification does not support a schema.");
        var outputFormat = Text(options, "output_format") ?? "md";
        var existingId = model == "extract" ? Text(options, "parse_job_id") : null;
        if (existingId is not null && !ValidId(existingId)) throw new ProviderRequestException("Invalid ByteIT parse job ID.");
        var s3 = model is "parse" or "extract" && Text(options, "input_connector") == "s3";
        if (s3 && options["input_connection_data"] is not JsonObject) throw new ProviderRequestException("ByteIT S3 input requires input_connection_data.");
        if (s3 && existingId is not null) throw new ProviderRequestException("Supply either an existing parse job ID or S3 input.");
        var parts = Array(Property(user, "content")).ToArray();
        var files = parts.Select(Document).OfType<DocumentInput>().ToArray();
        var remote = existingId is not null || s3;
        if (remote == (files.Length != 0)) throw new ProviderRequestException("ByteIT requires files in the latest user message or one remote input, not both.");
        if (model == "custom" && files.Length > 25) throw new ProviderRequestException("ByteIT custom jobs accept at most 25 files.");
        if (model == "custom" && !options.ContainsKey("user_prompt"))
        {
            var prompt = String(user, "content") ?? (parts.Length == 0 ? fallbackPrompt : string.Join("\n", parts
                .Where(part => String(part, "type") is "text" or "input_text").Select(part => String(part, "text")).Where(text => !string.IsNullOrWhiteSpace(text))));
            if (!string.IsNullOrWhiteSpace(prompt)) options["user_prompt"] = prompt;
        }

        using var api = clients.CreateClient(Id);
        using var download = clients.CreateClient(Documents);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        var token = deadline.Token;
        var results = new List<DocumentOutput>();
        var remaining = Limit;
        var doExtract = model is "parse" or "extract" && options["schema"] is JsonObject;
        var secretValues = ConnectionValues(options["input_connection_data"]).Concat(ConnectionValues(options["output_connection_data"]))
            .Append(key).ToHashSet(StringComparer.Ordinal);
        DocumentInput[][] groups = remote ? [[]] : model == "custom" ? [files] : files.Select(file => new[] { file }).ToArray();
        try
        {
            foreach (var group in groups)
            {
                var type = model == "extract" ? "parse" : model;
                var job = existingId;
                JsonElement? parsed = null;
                if (job is null)
                {
                    using var form = await UploadAsync(group, type, options, download, token);
                    job = JobId(await JsonAsync(HttpMethod.Post, $"{type}-jobs/", form), type);
                    parsed = await WaitAsync(job);
                }
                var completed = parsed;
                if (doExtract)
                {
                    var extraction = model == "extract" ? (JsonObject)options.DeepClone() : new JsonObject();
                    foreach (var field in new[] { "processing_options", "output_format", "include_extras", "file", "files", "input_connector",
                        "input_connection_data", "output_connector", "output_connection_data", "queue_for_batch", "nickname" }) extraction.Remove(field);
                    extraction["parse_job_id"] = job;
                    extraction["schema"] = options["schema"]!.DeepClone();
                    if (options.TryGetPropertyValue("extraction_complexity", out var complexity)) extraction["extraction_complexity"] = complexity?.DeepClone();
                    job = JobId(await JsonAsync(HttpMethod.Post, "extract-jobs/", JsonContent.Create(extraction)), "extract");
                    completed = await WaitAsync(job);
                }

                var extras = model == "custom" && Flag(options, "include_extras");
                var suffix = !doExtract && model == "parse" && options.ContainsKey("output_format") ? "?output_format=" + Uri.EscapeDataString(outputFormat)
                    : model == "custom" && options.ContainsKey("include_extras") ? "?include_extras=" + (extras ? "true" : "false") : "";
                using var result = await SendAsync(HttpMethod.Get, PathFor(job, "result/") + suffix, null);
                var bytes = await ReadBytesAsync(result, remaining, token);
                if (bytes.Length == 0) throw new JsonException("ByteIT returned an empty job result.");
                remaining -= bytes.Length;
                var mime = result.Content.Headers.ContentType?.MediaType;
                var archive = mime is "application/zip" or "application/x-zip-compressed" || (!doExtract && model == "parse" && outputFormat == "zip") || extras;
                var structured = !archive && (mime == "application/json" || doExtract || model == "classification"
                    || model == "custom" && options["schema"] is JsonObject || outputFormat == "json");
                var name = group.FirstOrDefault()?.Name;
                var disposition = result.Content.Headers.ContentDisposition;
                var filename = archive ? SafeName(disposition?.FileNameStar ?? disposition?.FileName?.Trim('"')) ?? $"{job}.zip" : null;
                results.Add(new(job, name, completed is { } raw ? Scrub(raw, secretValues) : null,
                    doExtract && parsed is { } parse ? Scrub(parse, secretValues) : null, archive ? null : Encoding.UTF8.GetString(bytes),
                    structured ? JsonSerializer.Deserialize<JsonElement>(bytes) : null,
                    filename is null ? null : new(filename, "application/zip", Convert.ToBase64String(bytes))));
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new ProviderRequestException("ByteIT job polling timed out.", 504);
        }
        return new(Guid.NewGuid().ToString("N"), model, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), results);

        async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content)
        {
            using var outbound = new HttpRequestMessage(method, path) { Content = content };
            outbound.Headers.Add("X-API-Key", key);
            // ByteIT errors can echo connector configuration; never return the vendor error body.
            var response = await api.SendAsync(outbound, HttpCompletionOption.ResponseHeadersRead, token);
            if (response.IsSuccessStatusCode) return response;
            var status = response.StatusCode;
            response.Dispose();
            throw new HttpRequestException($"ByteIT job request failed ({(int)status}).", null, status);
        }

        async Task<JsonElement> JsonAsync(HttpMethod method, string path, HttpContent? content = null)
        {
            using var result = await SendAsync(method, path, content);
            return await NativeHttp.ReadAsync<JsonElement>(result, Json, token);
        }

        async Task<JsonElement> WaitAsync(string job)
        {
            var delay = 1;
            while (true)
            {
                var state = await JsonAsync(HttpMethod.Get, PathFor(job, "status/"));
                switch (String(state, "processing_status"))
                {
                    case "completed": return await JsonAsync(HttpMethod.Get, PathFor(job));
                    case "queued" or "pending" or "processing":
                        await Task.Delay(TimeSpan.FromSeconds(delay), token);
                        delay = Math.Min(delay * 2, 10);
                        break;
                    case "failed" or "canceled" or "cancelled": throw new IOException("ByteIT document processing failed.");
                    default: throw new JsonException("ByteIT returned an unknown processing status.");
                }
            }
        }
    }

    private static string PathFor(string id, string suffix = "") => Uri.EscapeDataString(id) + "/" + suffix;
    private static bool ValidId(string? id) => id is { Length: > 0 and <= 256 } && id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-');
    private static string JobId(JsonElement body, string type) => String(Property(body, type + "_job"), "job_id") is { } id && ValidId(id)
        ? id : throw new JsonException("ByteIT returned no safe job ID.");
    private static string? Text(JsonObject options, string key) => options[key] is null ? null
        : options[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : throw new ProviderRequestException($"ByteIT {key} must be a string.");
    private static bool Flag(JsonObject options, string key) => options[key] is null ? false
        : options[key] is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : throw new ProviderRequestException($"ByteIT {key} must be a boolean.");

    private static IEnumerable<string> ConnectionValues(JsonNode? value) => value switch
    {
        JsonObject obj => obj.SelectMany(pair => ConnectionValues(pair.Value)),
        JsonArray arr => arr.SelectMany(ConnectionValues),
        JsonValue v when v.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) => [text],
        _ => []
    };

    private static JsonElement Scrub(JsonElement value, HashSet<string> secrets) => JsonSerializer.SerializeToElement(CleanValue(value, secrets), Json);

    private static object? CleanValue(JsonElement value, HashSet<string> secrets) => value.ValueKind switch
    {
        JsonValueKind.Object => value.EnumerateObject().Where(field => !ConnectorSecrets.Contains(field.Name))
            .ToDictionary(field => field.Name, field => CleanValue(field.Value, secrets)),
        JsonValueKind.Array => value.EnumerateArray().Select(item => CleanValue(item, secrets)).ToArray(),
        JsonValueKind.String when value.GetString() is { } text && secrets.Any(secret => text.Contains(secret, StringComparison.Ordinal)) => "[redacted]",
        _ => value
    };

    private sealed record DocumentInput(string Location, string? Mime, string? Name);
    private sealed record DocumentOutput(string JobId, string? Filename, JsonElement? Job, JsonElement? ParseJob,
        string? Text, JsonElement? StructuredOutput, Archive? File);
    private sealed record Archive(string Filename, string MediaType, string Data);
    private sealed record DocumentResult(string Id, string Model, long Created, List<DocumentOutput> Outputs);
}
