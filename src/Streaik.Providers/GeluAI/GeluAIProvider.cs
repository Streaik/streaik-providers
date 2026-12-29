using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class GeluAIRegistration
{
    public static IServiceCollection AddGeluAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, GeluAIProvider.Id, "https://api.gelu.ai/v1/");
        services.AddScoped<GeluAICompletions>();
        return services.AddProvider<GeluAIProvider>(GeluAIProvider.Id, "anthropic-version", GeluAIProvider.IsolationHeader, "Cache-Control");
    }
}

internal sealed class GeluAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleTextProvider(clients, credentials, Id, "messages", nativeOptionEnvelopes: true)
{
    internal const string Id = "geluai";
    internal const string IsolationHeader = "x-prompt-cache-isolation-key";

    protected override string ReadModelType(JsonElement model) => "language";
    protected override int? ReadContextWindow(JsonElement model)
        => base.ReadContextWindow(model) ?? ProviderModelJson.ReadInt32(model, "max_input_tokens");
    protected override string? ReadModelDescription(JsonElement model)
        => String(model, "launch_stage") is { } stage ? $"Launch stage: {stage}" : base.ReadModelDescription(model);

    protected override object BuildCompatiblePayload(ChatCompletionOptions request, bool stream)
    {
        var body = NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);
        if (body.Remove("max_tokens", out var cap)) body.TryAdd("max_completion_tokens", cap);
        if (stream) IncludeUsage(body);
        return body;
    }

    internal static void IncludeUsage(Dictionary<string, JsonElement> body)
    {
        var options = body.GetValueOrDefault("stream_options");
        if (options.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            NativeMediaOptions.Set(body, "stream_options", new { include_usage = true });
        else if (options.ValueKind == JsonValueKind.Object && !options.TryGetProperty("include_usage", out _))
        {
            var fields = options.EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
            NativeMediaOptions.Set(fields, "include_usage", true);
            NativeMediaOptions.Set(body, "stream_options", fields);
        }
    }
}

// Text completions take a rendered prompt, not messages. There is no public Gateway route.
public sealed class GeluAICompletions(IHttpClientFactory clients, IProviderCredentials credentials)
{
    private static Dictionary<string, JsonElement> Payload(JsonElement request, bool stream)
    {
        if (String(request, "model") is not { Length: > 0 } || String(request, "prompt") is not { Length: > 0 })
            throw new ProviderRequestException("Gelu text completions require a model and a non-empty string prompt.");
        var body = request.EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
        NativeMediaOptions.Set(body, "stream", stream);
        if (stream) GeluAIProvider.IncludeUsage(body);
        return body;
    }

    public async Task<JsonElement> CompleteAsync(JsonElement request, CancellationToken ct = default)
    {
        using var client = clients.CreateClient(GeluAIProvider.Id);
        return await NativeHttp.PostAsync<object, JsonElement>(client, "completions", Payload(request, false),
            NativeHttp.Bearer(RequiredKey(credentials, GeluAIProvider.Id)), new Dictionary<string, string>(), Json, ct);
    }

    public async IAsyncEnumerable<JsonElement> StreamAsync(JsonElement request, [EnumeratorCancellation] CancellationToken ct = default)
    {
        using var client = clients.CreateClient(GeluAIProvider.Id);
        await foreach (var frame in NativeHttp.StreamAsync<object, JsonElement>(client, "completions", Payload(request, true),
            NativeHttp.Bearer(RequiredKey(credentials, GeluAIProvider.Id)), new Dictionary<string, string>(), Json,
            part => part.TryGetProperty("error", out _), ct)) yield return frame;
    }
}
