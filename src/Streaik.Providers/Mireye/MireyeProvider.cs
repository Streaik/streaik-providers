using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.Mireye;

public static class MireyeRegistration
{
    public static IServiceCollection AddMireye(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, MireyeProvider.Id, "https://api.mireye.com/v1/");
        return services.AddProvider<MireyeProvider>(MireyeProvider.Id);
    }
}

internal sealed class MireyeProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "mireye";
    private const string Ask = "ask";
    private const int TextLimit = 4_000_000;
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase)
    {
        "model", "stream", "question", "input", "messages", "tools", "tool_choice", "store", "background", "previous_response_id", "conversation"
    };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        ct.ThrowIfCancellationRequested();
        if (!string.IsNullOrWhiteSpace(credentials.GetApiKey(Id)))
            yield return new() { Id = Ask, Name = "Mireye Earth Ask", OwnedBy = "Mireye", Type = "language", Tags = ["agent"],
                Description = "Natural-language geospatial Q&A over a US address or coordinate with field-level provenance." };
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = Prepare(request);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var deadline = Deadline(ct);
        var native = await NativeHttp.PostAsync<Dictionary<string, JsonElement>, JsonElement>(client, Ask, payload,
            NativeHttp.Bearer(key), headers, Json, deadline.Token);
        var result = SafeObject(native, key);
        var writer = new AgentResponses(Ask, Id);
        if (HasError(native)) return writer.Failed(result, Error(native, key)).Response!;
        var answer = Answer(result);
        writer.Add(writer.Message(answer, Citations(result, answer.Length)));
        return writer.Complete(result);
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var payload = Prepare(request);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var deadline = Deadline(ct);
        using var outbound = NativeHttp.Post("ask/stream", payload, NativeHttp.Bearer(key), headers, Json, "text/event-stream");
        using var response = await NativeHttp.SendAsync(client, outbound, deadline.Token);

        var writer = new AgentResponses(Ask, Id);
        var text = new StringBuilder();
        var textIndex = writer.NextIndex;
        yield return writer.Created();
        await foreach (var (eventName, data) in NativeHttp.ReadNamedSseAsync(response, deadline.Token))
        {
            if (data == "[DONE]") break;
            var native = JsonSerializer.Deserialize<JsonElement>(data, Json);
            var frame = SafeObject(native, key);
            var name = eventName is null or "message" ? String(frame, "type") : eventName;
            if (name == "error" || HasError(native))
            {
                if (text.Length != 0)
                    foreach (var part in writer.EndText(textIndex, text.ToString())) yield return part;
                yield return writer.Failed(frame, Error(native, key));
                yield break;
            }
            if (name == "delta" && String(frame, "text") is { Length: > 0 } delta)
            {
                if (text.Length == 0)
                    foreach (var part in writer.StartText()) yield return part;
                if (delta.Length > TextLimit - text.Length) throw new IOException("Mireye streamed text exceeds the size limit.");
                text.Append(delta);
                var partDelta = writer.TextDelta(textIndex, delta);
                partDelta.AdditionalProperties = NativeTextTask.Metadata(Id, new { @event = "delta", raw = frame });
                yield return partDelta;
            }
            else if (name == "final")
            {
                var answer = Answer(frame);
                var citations = Citations(frame, answer.Length);
                if (text.Length == 0)
                {
                    foreach (var part in writer.Text(answer, citations)) yield return part;
                }
                else
                {
                    // A final answer can extend streamed text, but must never be appended in full a second time.
                    if (answer.Length > text.Length && answer.StartsWith(text.ToString(), StringComparison.Ordinal))
                        yield return writer.TextDelta(textIndex, answer[text.Length..]);
                    foreach (var part in writer.EndText(textIndex, answer, citations)) yield return part;
                }
                yield return writer.Finished(frame);
                yield break;
            }
        }
        if (text.Length != 0)
            foreach (var part in writer.EndText(textIndex, text.ToString())) yield return part;
        yield return writer.Failed(new { }, "Mireye stream ended without its final event; discard the partial answer.");
    }

    private static Dictionary<string, JsonElement> Prepare(ResponseRequest request)
    {
        if (!string.Equals(request.Model, Ask, StringComparison.OrdinalIgnoreCase))
            throw new ProviderRequestException("Use the mireye/ask model.", 422);
        var choice = request.ToolChoice is JsonElement { ValueKind: JsonValueKind.String } element ? element.GetString() : request.ToolChoice as string;
        if (request.Tools?.Any() == true || request.ToolChoice is not null && choice is not ("auto" or "none"))
            throw new ProviderRequestException("Mireye Ask does not accept client tools.", 422);
        if (request.Text is { } config && String(Property(JsonSerializer.SerializeToElement(config, Json), "format"), "type") is { } format && format != "text")
            throw new ProviderRequestException("Mireye Ask supports text output only.", 422);

        var latest = (request.Input?.Items ?? []).OfType<ResponseInputMessage>().LastOrDefault(message => message.Role == ResponseRole.User);
        var question = latest?.Content.Text ?? (latest is null ? null : string.Join('\n', (latest.Content.Parts ?? []).Select(part =>
            part is InputTextPart text ? text.Text : throw new ProviderRequestException("Mireye Ask requires text input.", 422))));
        if (string.IsNullOrWhiteSpace(question)) question = request.Input?.Text;
        if (string.IsNullOrWhiteSpace(question)) question = request.Instructions;
        if (string.IsNullOrWhiteSpace(question)) throw new ProviderRequestException("Mireye requires a non-empty user question.");

        var payload = Read(Id, request.AdditionalProperties, Controls, legacyMetadata: true);
        foreach (var name in payload.Keys.Where(name => name is not ("address" or "lat" or "lng" or "include_trace")
            && name.ToLowerInvariant() is "address" or "lat" or "lng" or "include_trace").ToArray()) payload.Remove(name);
        var address = payload.GetValueOrDefault("address");
        var hasAddress = address.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(address.GetString());
        if (address.ValueKind != JsonValueKind.Undefined && !hasAddress)
            throw new ProviderRequestException("Mireye address must be a non-empty string.");
        var lat = Coordinate(payload, "lat", 90);
        var lng = Coordinate(payload, "lng", 180);
        if (hasAddress ? lat.HasValue || lng.HasValue : !lat.HasValue || !lng.HasValue)
            throw new ProviderRequestException("Mireye requires either an address or both lat and lng, not both forms.");
        if (hasAddress) Set(payload, "address", address.GetString()!.Trim());
        else
        {
            Set(payload, "lat", lat!.Value);
            Set(payload, "lng", lng!.Value);
        }
        if (!payload.TryGetValue("include_trace", out var trace)) Set(payload, "include_trace", false);
        else if (trace.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new ProviderRequestException("Mireye include_trace must be a boolean.");
        Set(payload, "question", question);
        return payload;
    }

    private static double? Coordinate(Dictionary<string, JsonElement> payload, string name, int limit)
    {
        if (!payload.TryGetValue(name, out var value)) return null;
        double number;
        var valid = value.ValueKind == JsonValueKind.Number ? value.TryGetDouble(out number)
            : double.TryParse(value.ValueKind == JsonValueKind.String ? value.GetString() : null, NumberStyles.Float, CultureInfo.InvariantCulture, out number);
        if (!valid || !double.IsFinite(number) || number < -limit || number > limit)
            throw new ProviderRequestException($"Mireye {name} must be finite and between {-limit} and {limit}.");
        return number;
    }

    private static CancellationTokenSource Deadline(CancellationToken ct)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(125));
        return deadline;
    }

    private static JsonElement SafeObject(JsonElement result, string key) => result.ValueKind == JsonValueKind.Object
        ? SafeResult(result, key) : throw new JsonException("Expected a Mireye response object.");

    private static string Answer(JsonElement result) => String(result, "answer") is { Length: <= TextLimit } answer ? answer
        : throw new JsonException("Missing or oversized Mireye answer.");

    private static bool HasError(JsonElement result) => Property(result, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);

    private static string Error(JsonElement result, string key)
        => ProviderErrorText.Sanitize(ProviderErrorText.FromJson(result) ?? String(result, "error"), [key]) ?? "Mireye Ask failed.";

    private static object[] Citations(JsonElement result, int length) => Array(Property(result, "citations"))
        .Select(citation => (Url: String(citation, "source_url"), Raw: citation))
        .Where(source => Uri.TryCreate(source.Url, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0)
        .Select(source => (object)new { type = "url_citation", url = source.Url, title = String(source.Raw, "source") ?? source.Url,
            start_index = 0, end_index = length, raw = source.Raw }).ToArray();
}
