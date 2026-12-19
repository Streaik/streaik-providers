using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.NaceAI;

public static class NaceAIRegistration
{
    public static IServiceCollection AddNaceAI(this IServiceCollection services)
    {
        foreach (var name in new[] { NaceAIProvider.Id, NaceAIProvider.Uploads })
            ProviderServiceCollectionExtensions.AddClient(services, name, "https://console.nace.ai/");
        return services.AddProvider<NaceAIProvider>(NaceAIProvider.Id, "Idempotency-Key");
    }
}

internal sealed partial class NaceAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IResponsesProvider, INativeChatOptionsProvider, IDecisionsProvider
{
    internal const string Id = "naceai", Uploads = Id + "-uploads";
    private const string Browser = "browser-run";
    internal const string BrowserTool = "naceai_browser_run", BrowserReceiptPrefix = "naceai-browser-";
    private const string DocumentTool = "naceai_documents";
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "stream", "input", "task", "tools", "tool_choice", "response_format", "previous_response_id", "wait_seconds" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id))) yield break;
        foreach (var id in DocumentModels.Keys) yield return new() { Id = id, Name = id, OwnedBy = Id, Type = "language" };
        yield return new() { Id = Browser, Name = "NaceAI Browser Run", OwnedBy = Id, Type = "language", Tags = ["agent"] };
        var (result, _) = await SendJsonAsync(HttpMethod.Get, "v1/models", null, null, ct);
        if (Property(result, "models") is not { ValueKind: JsonValueKind.Array } models) throw new JsonException("Missing NaceAI models.");
        var seen = new HashSet<string>(DocumentModels.Keys, StringComparer.OrdinalIgnoreCase) { Browser };
        foreach (var item in models.EnumerateArray())
        {
            if (String(item, "name") is not { Length: > 0 } id || !seen.Add(id)) continue;
            var description = String(item, "description");
            if (description?.StartsWith("Retired", StringComparison.OrdinalIgnoreCase) == true) continue;
            yield return new() { Id = id, Name = id, OwnedBy = Id, Type = "decision", Description = description, ContextWindow = 131072,
                Created = DateTimeOffset.TryParse(String(item, "release_date"), System.Globalization.CultureInfo.InvariantCulture, out var date)
                    ? date.ToUnixTimeSeconds() : null };
        }
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        await foreach (var evt in StreamResponseAsync(request, headers, ct))
        {
            if (evt is ResponseCompleted { Response: { } complete }) return complete;
            if (evt is ResponseFailed { Response: { } failed }) return failed;
        }
        throw new JsonException("NaceAI returned no terminal result.");
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var model = request.Model?.ToLowerInvariant();
        if (model is null || model != Browser && !DocumentModels.ContainsKey(model))
            throw new ProviderRequestException("Use a NaceAI document or browser model for chat and the Decisions endpoint for Drex models.", 422);
        var choice = request.ToolChoice is JsonElement { ValueKind: JsonValueKind.String } value ? value.GetString() : request.ToolChoice as string;
        if (request.Tools?.Any() == true || request.ToolChoice is not null && choice is not ("auto" or "none"))
            throw new ProviderRequestException("NaceAI runs do not accept client tools.", 422);
        if (request.PreviousResponseId is not null || request.Conversation is not null)
            throw new ProviderRequestException("Use the native run_id to continue a NaceAI browser run.", 422);

        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, Controls, legacyMetadata: true);
        var wire = new AgentResponses(model, Id);
        var latest = request.Input?.Items?.OfType<ResponseInputMessage>().LastOrDefault(message => message.Role == ResponseRole.User);
        var parts = latest?.Content.Parts ?? [];
        if (parts.Any(part => part is not (InputTextPart or InputFilePart or InputImagePart)))
            throw new ProviderRequestException("Unsupported NaceAI input content.", 422);
        var text = latest?.Content.Text ?? request.Input?.Text ?? string.Join('\n', parts.OfType<InputTextPart>().Select(part => part.Text));
        var format = request.Text is null ? default : Property(JsonSerializer.SerializeToElement(request.Text, Json), "format");
        var jobs = model == Browser ? BrowserAsync(request, text, parts.Any(part => part is not InputTextPart), format, options, wire, headers, ct)
            : DocumentsAsync(model, text, parts, format, options, wire, headers, ct);
        await foreach (var evt in jobs) yield return evt;
    }

    private string Key() => RequiredKey(credentials, Id);

    private async Task<(JsonElement Body, Dictionary<string, string> Headers)> SendJsonAsync(HttpMethod method, string path,
        object? body, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        using var message = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body, options: Json) };
        message.Headers.Authorization = new("Bearer", Key());
        if (headers is not null) NativeHttp.ApplyHeaders(message, headers);
        using var response = await NativeHttp.SendAsync(client, message, ct);
        var result = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        if (result.ValueKind != JsonValueKind.Object) throw new JsonException("NaceAI returned an invalid response.");
        return (result, NativeHttp.SafeResponseMetadataHeaders(response));
    }

    private async Task CancelAsync(HttpMethod method, string path)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var client = clients.CreateClient(Id);
        try { using var response = await SendAsync(client, method, path, null, "Bearer", Key(), new Dictionary<string, string>(), timeout.Token); }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { }
    }

    private JsonElement Safe(JsonElement result) => NativeMediaOptions.SafeResult(AgentWireMetadata.Safe(result), Key());
    private static string? ReadOption(Dictionary<string, JsonElement> options, string name)
        => options.GetValueOrDefault(name) switch
        {
            { ValueKind: JsonValueKind.String } value => value.GetString(),
            { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => null,
            _ => throw new ProviderRequestException($"NaceAI {name} must be a string.")
        };

    private static void ApplySchema(JsonElement format, string? field, Dictionary<string, JsonElement> options, string? alternate = null)
    {
        if (String(format, "type") is null or "text") return;
        if (field is null || String(format, "type") != "json_schema") throw new ProviderRequestException("NaceAI does not support this response format.", 422);
        if (options.ContainsKey(field) || alternate is not null && options.ContainsKey(alternate)) return;
        var schema = Property(format, "schema");
        if (schema.ValueKind == JsonValueKind.Undefined) schema = Property(Property(format, "json_schema"), "schema");
        if (schema.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("NaceAI requires a JSON schema object.");
        options[field] = schema;
    }
}
