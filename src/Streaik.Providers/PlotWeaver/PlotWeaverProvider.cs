using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class PlotWeaverRegistration
{
    public static IServiceCollection AddPlotWeaver(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, PlotWeaverProvider.Id, "https://api.plotweaver.app/v1/");
        return services.AddProvider<PlotWeaverProvider>(PlotWeaverProvider.Id);
    }
}

internal sealed partial class PlotWeaverProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IChatCompletionsProvider, INativeChatOptionsProvider, IChatAudioRoutingProvider,
      IStreamingSpeechProvider, ITranscriptionProvider, IRealtimeTokenProvider
{
    internal const string Id = "plotweaver";
    private const string Asr = "storm-asr-2.0", Beta = "storm-asr-3.0", Translation = "storm-mt-2.0";
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase) { "model", "input", "file", "text", "stream" };
    private static Action<HttpRequestHeaders> Auth(string key) => headers => headers.Add("X-API-Key", key);

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { Length: > 0 } key) yield break;
        await foreach (var model in StaticModelListing.ListAsync(Id, key, ct)) yield return model;
        using var client = clients.CreateClient(Id);
        var voices = await NativeHttp.GetAsync<JsonElement>(client, "voices?type=builtin", Auth(key), ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var voice in voices.EnumerateArray())
        {
            if (String(voice, "type") != "builtin" || String(voice, "voice_id") is not { } id || !VoiceId(id) || !seen.Add(id)) continue;
            // A voice can be used cross-lingually and on different engines. Don't pin its sample engine.
            yield return new() { Id = $"speech/{id}", Name = String(voice, "name") ?? id, Type = "speech", OwnedBy = "PlotWeaver", Tags = ["voice"] };
        }
    }

    private static bool VoiceId(string id) => id.Length > 0 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
    public bool IsSpeechModel(string model) => model is "speech" or "storm-v1" or "storm-gust" or "storm-v3"
        || model.StartsWith("speech/", StringComparison.Ordinal) && VoiceId(model[7..]);
    public bool IsTranscriptionModel(string model) => model is Asr or Beta;

    public async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        NativeTextTask.Validate(request);
        if (request.Model != Translation || request.Messages.Any(m => m.ToolCalls?.Any() == true || m.ToolCallId is not null)
            || request.ToolChoiceOption is ChatCompletionNamedToolChoice || request.ToolChoice is not (null or "none"))
            throw new ProviderRequestException("PlotWeaver translation accepts text only.", 422);
        var text = NativeTextTask.Text(request.Messages.LastOrDefault(m => m.Role == "user")?.Content
            ?? throw new ProviderRequestException("Translation requires user text."));
        var options = Read(Id, request.AdditionalProperties, Controls, legacyMetadata: true);
        var source = StringOption(options, "source_language");
        var target = StringOption(options, "target_language");
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(target))
            throw new ProviderRequestException("Translation requires text, source and target languages.", 422);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var payload = new { text, source_language = source, target_language = target };
        using var message = NativeHttp.Post("translations", payload, Auth(key), headers, Json, "application/json");
        using var response = await NativeHttp.SendAsync(client, message, ct);
        var raw = SafeResult(await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key);
        var result = NativeTextTask.Result(request.Model, Id, String(raw, "translated_text") ?? throw new JsonException("Missing PlotWeaver translation."),
            new { body = raw, headers = HttpSpeechAudio.Headers(response, key) });
        ReportedProviderCost.Chat(result.AdditionalProperties, text.EnumerateRunes().Count() * 0.09m / 1000m);
        return result;
    }

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        yield return NativeTextTask.Completed(await CompleteChatAsync(request, headers, ct));
    }

    public async Task<RealtimeTokenResponse> CreateRealtimeTokenAsync(string model, RealtimeTokenRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (model != Asr) throw new ProviderRequestException("Use STORM ASR 2.0 for realtime transcription.");
        RealtimeOptions.ValidateNativeConfig(request.SessionConfig);
        if (RealtimeOptions.Read(request, Id).Any(p => p.Key != "ttl_seconds" || p.Value is not JsonValue value
            || !value.TryGetValue<int>(out var ttl) || ttl != 60)) throw new ProviderRequestException("PlotWeaver uses 60-second transcription tokens.");
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var raw = await NativeHttp.PostAsync<object, JsonElement>(client, "tokens", new { scopes = new[] { "transcription" }, ttl_seconds = 60 },
            Auth(key), new Dictionary<string, string>(), Json, ct);
        var token = RealtimeOptions.Required(raw, "token", key);
        var expiry = RealtimeOptions.ReadDate(String(raw, "expires_at"))?.ToUnixTimeSeconds();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (token.Contains(key, StringComparison.Ordinal) || !Regex.IsMatch(token, @"\Apw_tmp_[A-Za-z0-9._-]{1,4096}\z")
            || expiry is null || expiry <= now || expiry > now + 65 || HttpFileTranscription.Number(raw, "expires_in") != 60
            || Property(raw, "scopes") is not { ValueKind: JsonValueKind.Array } scopes || scopes.GetArrayLength() != 1
            || scopes[0].ValueKind != JsonValueKind.String || scopes[0].GetString() != "transcription")
            throw new JsonException("Invalid PlotWeaver transcription token.");
        return new() { Url = "wss://api.plotweaver.app/v1/transcriptions/stream", Token = token, ExpiresAt = expiry };
    }
}
