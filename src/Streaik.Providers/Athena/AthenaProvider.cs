using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class AthenaProviderRegistration
{
    public static IServiceCollection AddAthena(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, AthenaProvider.Id, "https://api.athenaintel.com/");
        return services.AddProvider<AthenaProvider>(AthenaProvider.Id);
    }
}

internal sealed class AthenaProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IResponsesProvider, INativeChatOptionsProvider, IModelListingProvider
{
    internal const string Id = "athena";

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        ct.ThrowIfCancellationRequested();
        if (!string.IsNullOrWhiteSpace(credentials.GetApiKey(Id)))
            yield return new() { Id = "general", Name = "General", OwnedBy = "Athena", Type = "language", Tags = ["agent"] };
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (text, raw) = await InvokeAsync(request, headers, ct);
        var wire = new AgentResponses("general", Id);
        if (text.Length > 0) wire.Add(wire.Message(text));
        return wire.Complete(raw);
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var (text, raw) = await InvokeAsync(request, headers, ct);
        var wire = new AgentResponses("general", Id);
        yield return wire.Created();
        if (text.Length > 0)
        {
            foreach (var part in wire.StartText()) yield return part;
            yield return wire.TextDelta(0, text);
            foreach (var part in wire.EndText(0, text)) yield return part;
        }
        yield return wire.Finished(raw);
    }

    private async Task<(string Text, JsonElement Raw)> InvokeAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Model != "general") throw new ProviderRequestException("Athena supports the general agent only.");
        if (request.Tools?.Count > 0) throw new ProviderRequestException("Athena executes its configured agent tools, not gateway tools.", 422);
        var native = AgentResponses.Options(request, Id);
        native.TryAdd("config", JsonSerializer.SerializeToElement(new { }));
        var messages = new List<object>();
        if (!string.IsNullOrWhiteSpace(request.Instructions)) messages.Add(new { role = "system", content = request.Instructions });
        if (!string.IsNullOrWhiteSpace(request.Input?.Text)) messages.Add(new { role = "user", content = request.Input.Text });
        foreach (var item in request.Input?.Items ?? [])
        {
            if (item is not ResponseInputMessage message) throw new ProviderRequestException("Athena input must contain conversation messages.", 422);
            object content = message.Content.Text is { } text ? text : Content(message.Content.Parts ?? []);
            messages.Add(new { role = message.Role.ToString().ToLowerInvariant(), content });
        }
        if (messages.Count > 0) NativeMediaOptions.Set(native, "messages", messages);
        else if (native.GetValueOrDefault("messages").ValueKind != JsonValueKind.Array)
            throw new ProviderRequestException("Athena requires messages in the request or in provider options.");

        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        client.Timeout = TimeSpan.FromMinutes(6);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(client.Timeout);
        var result = await NativeHttp.PostAsync<Dictionary<string, JsonElement>, JsonElement>(client, "api/v0/agents/general/invoke", native,
            outbound => outbound.Add("X-API-KEY", key), headers, Json, deadline.Token);
        if (result.ValueKind != JsonValueKind.Object) throw new JsonException("Invalid Athena agent response.");
        var raw = NativeMediaOptions.SafeResult(result, key);
        var output = string.Concat(Array(Property(raw, "messages")).Where(item =>
            (String(item, "role") ?? String(item, "type"))?.ToLowerInvariant() is "assistant" or "ai")
            .Select(item => Property(item, "content")).Select(content => content.ValueKind == JsonValueKind.String
                ? content.GetString() : string.Concat(Array(content).Select(part => String(part, "text")))));
        if (output.Length == 0 && Property(raw, "structured_output") is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } structured)
            output = structured.GetRawText();
        return (output, raw);
    }

    private static object Content(IEnumerable<ResponseContentPart> parts)
    {
        var items = parts.Select(part => JsonSerializer.SerializeToElement(part, ResponseJson.Default)).ToArray();
        if (items.All(part => String(part, "type") is "input_text" or "output_text"))
            return string.Concat(items.Select(part => String(part, "text")));
        return items.Select(part => String(part, "type") is "input_text" or "output_text"
            ? JsonSerializer.SerializeToElement(new { type = "text", text = String(part, "text") }) : part).ToArray();
    }
}
