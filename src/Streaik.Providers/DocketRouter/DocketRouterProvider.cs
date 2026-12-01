using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class DocketRouterProviderRegistration
{
    public static IServiceCollection AddDocketRouter(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, "docketrouter", "https://docketrouter.ai/api/v1/");
        services.AddHttpClient("docketrouter", client => client.Timeout = TimeSpan.FromSeconds(150));
        return services.AddProvider<DocketRouterProvider>("docketrouter");
    }
}

internal sealed class DocketRouterProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IChatCompletionsProvider, INativeChatOptionsProvider, IModelListingProvider
{
    private const string Id = "docketrouter";
    private const int MaxTokens = 8192;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        // This catalog is public. Never attach the inference credential.
        var root = await NativeHttp.GetAsync<JsonElement>(client, "models", _ => { }, ct);
        var callable = Property(root, "callable_models");
        var allowlist = callable.ValueKind == JsonValueKind.Array
            ? Array(callable).Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()).ToHashSet(StringComparer.Ordinal)
            : null;
        foreach (var item in Array(Property(root, "data")))
        {
            var id = String(item, "id");
            var flag = Property(item, "callable").ValueKind;
            if (string.IsNullOrWhiteSpace(id) || flag == JsonValueKind.False
                || (allowlist is null ? flag != JsonValueKind.True : !allowlist.Contains(id))) continue;
            var model = item.Deserialize<Model>(Json)!;
            model.Id = LocalModel(id);
            model.Name = string.IsNullOrWhiteSpace(model.Name) ? id : model.Name;
            model.OwnedBy ??= "DocketRouter";
            model.Type = "language";
            model.MaxTokens = Math.Min(model.MaxTokens ?? MaxTokens, MaxTokens);
            yield return model;
        }
    }

    public async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        var root = await NativeHttp.PostAsync<Dictionary<string, JsonElement>, JsonElement>(client, "chat/completions",
            Payload(request, false), NativeHttp.Bearer(RequiredKey(credentials, Id)), headers, Json, ct);
        CheckError(root);
        var result = root.Deserialize<ChatCompletion>(Json)!;
        MergeMetadata(result.AdditionalProperties ??= [], root, [], default);
        return result;
    }

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        Dictionary<string, JsonElement> report = [];
        JsonElement lastUsage = default;
        await foreach (var root in NativeHttp.StreamAsync<Dictionary<string, JsonElement>, JsonElement>(client, "chat/completions",
            Payload(request, true), NativeHttp.Bearer(RequiredKey(credentials, Id)), headers, Json, _ => false, ct))
        {
            CheckError(root);
            if (Property(root, "usage") is { ValueKind: JsonValueKind.Object } usage) lastUsage = usage;
            var part = root.Deserialize<ChatCompletionUpdate>(Json)!;
            MergeMetadata(part.AdditionalProperties ??= [], root, report, lastUsage);
            yield return part;
        }
    }

    private static Dictionary<string, JsonElement> Payload(ChatCompletionOptions request, bool stream)
    {
        var body = NativeOptionsPayload.Build(request, Id, Json, stream);
        body["model"] = JsonSerializer.SerializeToElement(LocalModel(request.Model));
        if (Array(body.GetValueOrDefault("tools")).Any() || Array(body.GetValueOrDefault("functions")).Any())
            throw new ProviderRequestException("DocketRouter does not support tool calls.");

        var messages = Array(body.GetValueOrDefault("messages")).Select(message =>
        {
            var role = String(message, "role");
            if (role == "developer") role = "system";
            if (role is not ("system" or "user" or "assistant") || Property(message, "tool_calls").ValueKind != JsonValueKind.Undefined
                || Property(message, "function_call").ValueKind != JsonValueKind.Undefined)
                throw new ProviderRequestException("DocketRouter accepts only system, user, and assistant text messages.");
            return new { role, content = Text(Property(message, "content")) };
        }).ToArray();
        body["messages"] = JsonSerializer.SerializeToElement(messages);

        if (!body.ContainsKey("max_tokens") && body.TryGetValue("max_completion_tokens", out var maxCompletion))
            body["max_tokens"] = maxCompletion;
        if (body.TryGetValue("max_tokens", out var max) && (max.ValueKind != JsonValueKind.Number
            || !max.TryGetInt32(out var tokens) || tokens is < 1 or > MaxTokens))
            throw new ProviderRequestException($"DocketRouter max_tokens must be between 1 and {MaxTokens}.");

        foreach (var key in new[] { "tools", "tool_choice", "functions", "function_call", "parallel_tool_calls", "store", "stream_options", "reasoning_effort", "max_completion_tokens" })
            body.Remove(key);
        return body;
    }

    private static string Text(JsonElement content)
    {
        if (content.ValueKind == JsonValueKind.String) return content.GetString()!;
        if (content.ValueKind != JsonValueKind.Array) throw new ProviderRequestException("DocketRouter requires text message content.");
        return string.Concat(Array(content).Select(part => String(part, "type") is "text" or "input_text" or "output_text"
            ? String(part, "text") ?? "" : throw new ProviderRequestException("DocketRouter does not support image, audio, or file content.")));
    }

    private static void MergeMetadata(Dictionary<string, JsonElement> extensions, JsonElement root,
        Dictionary<string, JsonElement> report, JsonElement lastUsage)
    {
        if (Property(root, Id) is { ValueKind: JsonValueKind.Object } native)
            foreach (var field in native.EnumerateObject()) report[field.Name] = field.Value;
        var usage = Property(root, "usage");
        if (usage.ValueKind != JsonValueKind.Object) usage = lastUsage;
        if (report.Count == 0 && usage.ValueKind != JsonValueKind.Object) return;

        var metadata = Property(root, "metadata") is { ValueKind: JsonValueKind.Object } existing
            ? existing.EnumerateObject().ToDictionary(p => p.Name, p => p.Value) : [];
        if (report.Count > 0) metadata[Id] = JsonSerializer.SerializeToElement(report);
        if (usage.ValueKind == JsonValueKind.Object) metadata[$"{Id}.usage"] = usage;
        extensions["metadata"] = JsonSerializer.SerializeToElement(metadata);
    }

    private static void CheckError(JsonElement root)
    {
        if (Property(root, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            throw new ProviderRequestException("DocketRouter returned a chat error.", 502);
    }

    private static string LocalModel(string model)
        => model.StartsWith(Id + "/", StringComparison.OrdinalIgnoreCase) ? model[(Id.Length + 1)..] : model;
}
