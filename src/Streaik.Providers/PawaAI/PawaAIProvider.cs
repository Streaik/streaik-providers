using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class PawaAIRegistration
{
    public static IServiceCollection AddPawaAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, PawaAIProvider.Id, "https://api.pawa-ai.com/v1/");
        return services.AddProvider<PawaAIProvider>(PawaAIProvider.Id);
    }
}

internal sealed partial class PawaAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IChatAudioRoutingProvider
{
    internal const string Id = "pawaai";
    private const string AgentPrefix = "agent/";
    protected override string ChatEndpointPath => "chat/request";
    protected override bool AcceptChatOptionEnvelopes => true;

    private static bool IsParser(string model) => model.Contains("parser", StringComparison.OrdinalIgnoreCase);
    internal static bool UsesResponses(string model) => model.StartsWith(AgentPrefix, StringComparison.OrdinalIgnoreCase) || IsParser(model);
    public bool IsSpeechModel(string model) => !UsesResponses(model) && (model.Contains("tts", StringComparison.OrdinalIgnoreCase)
        || model.Contains("text-to-speech", StringComparison.OrdinalIgnoreCase));
    public bool IsTranscriptionModel(string model) => !UsesResponses(model) && (model.Contains("stt", StringComparison.OrdinalIgnoreCase)
        || model.Contains("speech-to-text", StringComparison.OrdinalIgnoreCase) || model.Contains("asr", StringComparison.OrdinalIgnoreCase));

    private static Dictionary<string, JsonElement> NativeFields(IReadOnlyDictionary<string, JsonElement>? options, IReadOnlySet<string> reserved)
    {
        var fields = options?.GetValueOrDefault("providerMetadata") is { ValueKind: JsonValueKind.Object } legacy
            ? NativeMediaOptions.Read(Id, new Dictionary<string, JsonElement> { ["providerOptions"] = legacy }, reserved) : new(StringComparer.Ordinal);
        foreach (var (name, value) in NativeMediaOptions.Read(Id, options, reserved)) fields[name] = value;
        return fields;
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        var key = ApiKey();
        List<Model> chat = [];
        foreach (var row in Array(Property(await FetchModelsAsync(key, ct), "data")))
        {
            if ((String(row, "name") ?? String(row, "id")) is not { Length: > 0 } id || Property(row, "active").ValueKind == JsonValueKind.False) continue;
            var native = String(row, "modelType");
            var context = Property(row, "contextLength");
            var input = String(row, "inputType");
            var output = String(row, "outputType");
            var types = native switch
            {
                "chat" or "parsing" => new[] { "language" },
                "embedding" => ["embedding"],
                "voice" when input == "audio" && output == "audio" => ["transcription", "speech"],
                "voice" when input == "audio" => ["transcription"],
                "voice" when output == "audio" => ["speech"],
                _ => new[] { IsSpeechModel(id) ? "speech" : IsTranscriptionModel(id) ? "transcription" : "language" }
            };
            foreach (var type in types)
            {
                var item = new Model { Id = id, Name = String(row, "aliasName") ?? id, OwnedBy = Id, Type = type,
                    ContextWindow = context.ValueKind == JsonValueKind.Number && context.TryGetInt32(out var size) ? size : null };
                if (type == "language" && native != "parsing" && !UsesResponses(id)) chat.Add(item);
                yield return item;
            }
        }
        if (chat.Count == 0) yield break;
        foreach (var agent in await ActiveAgentsAsync(key, ct, optional: true))
        {
            var reference = String(agent, "agentReferenceId")!;
            var created = DateTimeOffset.TryParse(String(agent, "createdAt"), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var time) ? time.ToUnixTimeSeconds() : (long?)null;
            foreach (var model in chat)
                yield return new Model { Id = $"{AgentPrefix}{reference}/{model.Id}", Name = $"{String(agent, "name")} {model.Name}",
                    Description = String(agent, "description"), OwnedBy = Id, Type = "language", Tags = ["agent"],
                    ContextWindow = model.ContextWindow, Created = created };
        }
    }

    private async Task<JsonElement[]> ActiveAgentsAsync(string key, CancellationToken ct, bool optional = false)
    {
        using var client = CreateClient();
        JsonElement raw;
        try { raw = await NativeHttp.GetAsync<JsonElement>(client, "agents/view", Bearer(key), ct); }
        catch (HttpRequestException error) when (optional && error.StatusCode is not null) { return []; }
        return Array(Property(raw, "data")).Where(row => string.Equals(String(row, "status"), "active", StringComparison.OrdinalIgnoreCase)
            && String(row, "agentReferenceId") is { Length: > 0 } reference && !reference.Contains('/')).ToArray();
    }
}
