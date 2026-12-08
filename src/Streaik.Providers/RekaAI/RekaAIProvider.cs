using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.RekaAI;

public static class RekaAIRegistration
{
    public static IServiceCollection AddRekaAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, RekaAIProvider.Id, "https://api.reka.ai/v1/");
        return services.AddProvider<RekaAIProvider>(RekaAIProvider.Id);
    }
}

internal sealed partial class RekaAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, ITranscriptionProvider, INativeAudioTranscriptionProvider
{
    internal const string Id = "rekaai";
    internal const string VideoFilenamePrefix = "streaik-reka-video:";
    private const string Research = "reka-flash-research", Stt = "reka-flash-3-stt";
    private static readonly string[] VideoExtensions = [".mp4", ".webm", ".mov", ".mkv", ".mpeg", ".avi"];

    protected override Action<HttpRequestHeaders> ChatAuth() => Authenticate(ApiKey());
    private static Action<HttpRequestHeaders> Authenticate(string key) => headers => headers.Add("X-Api-Key", key);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { Length: > 0 } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = CreateClient();
        var result = await NativeHttp.GetAsync<JsonElement>(client, "models", Authenticate(key), ct);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in Array(Property(result, "data")))
        {
            if (String(row, "id") is not { Length: > 0 } listed) continue;
            var model = NativeModel(listed);
            if (model.Length == 0 || !seen.Add(model)) continue;
            var pricing = Property(row, "pricing");
            var input = ProviderPrices.TokenPrice(Property(pricing, "prompt"));
            var output = ProviderPrices.TokenPrice(Property(pricing, "completion"));
            yield return new()
            {
                Id = model, Name = String(row, "name") ?? model, OwnedBy = String(row, "owned_by") ?? "RekaAI",
                Description = String(row, "description"), Type = model.Equals(Stt, StringComparison.OrdinalIgnoreCase) ? "transcription" : "language",
                ContextWindow = Integer(row, "context_length"), MaxTokens = Integer(row, "max_output_length"),
                Pricing = input is > 0 && output is > 0 ? new() { Input = input.Value, Output = output.Value } : null
            };
        }
        if (!seen.Contains(Research)) yield return new() { Id = Research, Name = Research, OwnedBy = "RekaAI", Type = "language", Description = "Research with real-time web sources." };
        if (!seen.Contains(Stt)) yield return new() { Id = Stt, Name = "RekaAI STT", OwnedBy = "RekaAI", Type = "transcription" };
    }

    private static string NativeModel(string value) => value.StartsWith(Id + "/", StringComparison.OrdinalIgnoreCase) ? value[(Id.Length + 1)..] : value;
    private static int? Integer(JsonElement row, string name) => Property(row, name) is { ValueKind: JsonValueKind.Number } field && field.TryGetInt32(out var number) ? number : null;

    protected override void PrepareCompatibleRequest(ChatCompletionOptions request)
    {
        base.PrepareCompatibleRequest(request);
        if (request.Tools?.Any() != true) request.ToolChoice = null;
        foreach (var message in request.Messages)
        {
            if (message.Role != "user" || message.Content.Kind != ChatMessageContentKind.Parts) continue;
            var parts = message.Content.ToJsonElement().EnumerateArray().Select(part =>
            {
                var file = Property(part, "file");
                var data = String(file, "file_data") ?? String(file, "file_url");
                var filename = String(file, "filename");
                if (String(part, "type") != "file" || string.IsNullOrWhiteSpace(data)) return part;
                var remote = Uri.TryCreate(data, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";
                if (!data.StartsWith("data:video/", StringComparison.OrdinalIgnoreCase)
                    && filename?.StartsWith(VideoFilenamePrefix, StringComparison.Ordinal) != true
                    && !VideoExtensions.Any(ext => filename?.EndsWith(ext, StringComparison.OrdinalIgnoreCase) == true
                        || remote && uri!.AbsolutePath.EndsWith(ext, StringComparison.OrdinalIgnoreCase))) return part;
                if (!remote && !data.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) data = "data:video/mp4;base64," + data;
                return JsonSerializer.SerializeToElement(new { type = "video_url", video_url = data });
            }).ToArray();
            message.Content = JsonSerializer.SerializeToElement(parts);
        }
    }

    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var reply = await base.CompleteChatAsync(request, headers, ct);
        reply.AdditionalProperties = ReportedProviderCost.Chat(reply.AdditionalProperties, ResearchCost(request, reply.Model));
        return reply;
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        string? finish = null;
        await foreach (var part in base.StreamChatAsync(request, headers, ct))
        {
            if (string.IsNullOrWhiteSpace(part.Model) || part.Model == "default") part.Model = request.Model;
            var reason = part.Choices.Select(choice => choice.FinishReason).FirstOrDefault(reason => !string.IsNullOrWhiteSpace(reason) && reason != "thinking_end");
            finish = reason ?? finish;
            if (part.Usage is not null && !part.Choices.Any() && finish is not null)
                part.Choices = [new() { Index = 0, Delta = new(), FinishReason = finish }];
            if (reason is not null || part.Usage is not null)
                part.AdditionalProperties = ReportedProviderCost.Chat(part.AdditionalProperties, ResearchCost(request, part.Model));
            yield return part;
        }
    }

    private static decimal? ResearchCost(ChatCompletionOptions request, string? model)
    {
        if (!string.Equals(NativeModel(string.IsNullOrWhiteSpace(model) || model == "default" ? request.Model : model), Research, StringComparison.OrdinalIgnoreCase)) return null;
        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, new HashSet<string>());
        var tier = Normalize(request.ReasoningEffort?.Value) ?? ReadTier(options);
        return tier switch { "low" => .035m, "high" => .060m, _ => .025m };

        static string? ReadTier(IReadOnlyDictionary<string, JsonElement> fields)
        {
            foreach (var name in new[] { "reasoning_effort", "reasoningEffort", "thinking_tier", "thinkingTier", "thinking_level", "thinkingLevel", "parallel_thinking", "parallelThinking", "research_mode", "researchMode", "thinking", "reasoning", "effort", "level", "tier", "mode" })
                if (fields.TryGetValue(name, out var value))
                {
                    var result = value.ValueKind switch
                    {
                        JsonValueKind.String => Normalize(value.GetString()),
                        JsonValueKind.Object => ReadTier(value.EnumerateObject().GroupBy(field => field.Name).ToDictionary(group => group.Key, group => group.Last().Value)),
                        _ => null
                    };
                    if (result is not null) return result;
                }
            return null;
        }

        static string? Normalize(string? value) => value?.Trim().ToLowerInvariant().Replace('_', '-') switch
        {
            "low" or "parallel-thinking-low" or "parallel-low" => "low",
            "high" or "parallel-thinking-high" or "parallel-high" => "high", _ => null
        };
    }
}
