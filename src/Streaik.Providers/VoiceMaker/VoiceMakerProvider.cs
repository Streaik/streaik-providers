using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class VoiceMakerRegistration
{
    public static IServiceCollection AddVoiceMaker(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, VoiceMakerProvider.Id, "https://api.myvoicemaker.ai/dev/v1/");
        PublicMediaDelivery.AddClient(services, VoiceMakerProvider.Assets);
        return services.AddProvider<VoiceMakerProvider>(VoiceMakerProvider.Id);
    }
}

internal sealed partial class VoiceMakerProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IChatCompletionsProvider, INativeChatOptionsProvider, IChatAudioRoutingProvider,
        ISpeechProvider, IStreamingSpeechEventsProvider, ITranscriptionProvider, IVideoProvider, IRealtimeTokenProvider
{
    internal const string Id = "voicemaker", Assets = Id + "-assets";
    internal const string Speech = "tts", Transcription = "transcribe", Animate = "animate";
    private const string SocketBase = "wss://api.myvoicemaker.ai/dev/v1/";
    private static readonly string[] Actions = ["explain", "summarize", "translate", "simplify"];
    private static readonly string[] Languages = ["en", "yo", "ig", "ha", "pcm"];
    private static readonly HashSet<string> TaskControls = new(StringComparer.OrdinalIgnoreCase) { "model", "action", "messages", "stream", "text" };
    private static readonly HashSet<string> TokenControls = new(StringComparer.OrdinalIgnoreCase) { "type", "token" };

    public bool IsSpeechModel(string model) => model == Speech;
    public bool IsTranscriptionModel(string model) => model == Transcription;
    private string Key() => RequiredKey(credentials, Id);
    private static System.Action<System.Net.Http.Headers.HttpRequestHeaders> Bearer(string key) => NativeHttp.Bearer(key);
    private static string? StringOption(Dictionary<string, JsonElement> body, string field)
        => body.GetValueOrDefault(field) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    private static double? Number(JsonElement body, string field)
        => Property(body, field) is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out var number) ? number : null;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id))) yield break;
        yield return Model(Speech, "Speech", "speech", ["realtime"]);
        yield return Model(Transcription, "Transcription", "transcription", ["realtime"]);
        yield return Model(Animate, "Animate", "video", ["video"]);
        foreach (var action in Actions)
        {
            ct.ThrowIfCancellationRequested();
            yield return Model(action, char.ToUpperInvariant(action[0]) + action[1..], "language", action == "translate" ? ["translate"] : null);
        }
        await Task.CompletedTask;
    }

    private static Model Model(string id, string name, string type, string[]? tags) => new() { Id = id, Name = name, Type = type, Tags = tags, OwnedBy = "VoiceMaker" };

    public async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!Actions.Contains(request.Model, StringComparer.Ordinal)) throw new ProviderRequestException("Unknown VoiceMaker text action.");
        NativeTextTask.Validate(request);
        if (request.Messages.Any(message => message.ToolCalls?.Any() == true || message.ToolCallId is not null))
            throw new ProviderRequestException("VoiceMaker text actions do not accept tool calls.", 422);
        var text = request.Messages.LastOrDefault(message => message.Role == "user") is { } user ? NativeTextTask.Text(user.Content) : null;
        if (string.IsNullOrWhiteSpace(text) || text.Length > 12000) throw new ProviderRequestException("VoiceMaker requires 1–12,000 characters of user text.", 422);
        var body = Read(Id, request.AdditionalProperties, TaskControls);
        body.TryAdd("language", JsonSerializer.SerializeToElement("en"));
        var source = StringOption(body, "language");
        var target = StringOption(body, "target_language");
        if (!Languages.Contains(source)) throw new ProviderRequestException("VoiceMaker text actions require a supported input language.", 422);
        if (request.Model == "translate" && (!Languages.Contains(target) || source == target))
            throw new ProviderRequestException("VoiceMaker translation requires a different supported target_language.", 422);
        if (request.Model != "translate" && body.ContainsKey("target_language"))
            throw new ProviderRequestException("VoiceMaker target_language only applies to translation.", 422);
        Set(body, "text", text);
        Set(body, "action", request.Model);
        var key = Key();
        using var client = clients.CreateClient(Id);
        var result = await NativeHttp.PostAsync<object, JsonElement>(client, "explain", body, Bearer(key), headers, Json, ct);
        return NativeTextTask.Result(request.Model, Id, String(result, "result") ?? throw new JsonException("VoiceMaker returned no text result."), SafeResult(result, key));
    }

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        yield return NativeTextTask.Completed(await CompleteChatAsync(request, headers, ct));
    }

    public async Task<RealtimeTokenResponse> CreateRealtimeTokenAsync(string model, RealtimeTokenRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        RealtimeOptions.ValidateNativeConfig(request.SessionConfig);
        var kind = model switch { Speech => "tts", Transcription => "asr", _ => throw new ProviderRequestException("VoiceMaker realtime requires tts or transcribe.") };
        var body = ReadScoped(Id, request.SessionConfig?.ProviderOptions, TokenControls);
        var ttl = 60;
        if (body.TryGetValue("expires_in", out var duration) && (duration.ValueKind != JsonValueKind.Number || !duration.TryGetInt32(out ttl) || ttl is < 10 or > 300))
            throw new ProviderRequestException("VoiceMaker expires_in must be an integer from 10 to 300.");
        var key = Key();
        using var client = clients.CreateClient(Id);
        var raw = await NativeHttp.PostAsync<object, JsonElement>(client, "auth/stream-token", new { type = kind, expires_in = ttl }, Bearer(key), headers, Json, ct);
        var token = RealtimeOptions.Required(raw, "token", key);
        var expiry = RealtimeOptions.ReadDate(String(raw, "expires_at"));
        var now = DateTimeOffset.UtcNow;
        if (token.Length is < 6 or > 4096 || !token.StartsWith("vmst_", StringComparison.Ordinal)
            || token.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.'))
            || String(raw, "type") != kind || expiry is null || expiry <= now || expiry > now.AddSeconds(ttl + 5))
            throw new JsonException("VoiceMaker returned an invalid stream token or expiry.");
        return new() { Token = token, ExpiresAt = expiry.Value.ToUnixTimeSeconds(), Url = SocketBase + model + "/stream" };
    }

    private static async Task<JsonElement> WaitForJobAsync(HttpClient client, JsonElement body, string path, string idField,
        string key, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (String(body, "status") == "completed") return body;
        var id = String(body, idField);
        if (String(body, "status") is not "failed" && !NativeVideoMedia.ValidId(id)) throw new JsonException("VoiceMaker returned no valid job ID.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            while (true)
            {
                switch (String(body, "status"))
                {
                    case "completed": return body;
                    case "failed": throw new ProviderRequestException(NativeVideoMedia.Failure(body, key, "VoiceMaker job failed."), 502);
                    case "queued": case "processing": break;
                    default: throw new JsonException("VoiceMaker returned an unknown job status.");
                }
                await Task.Delay(TimeSpan.FromSeconds(1), deadline.Token);
                using var response = await SendAsync(client, HttpMethod.Get, path + "/" + Uri.EscapeDataString(id!), null, "Bearer", key, headers, deadline.Token);
                body = await NativeHttp.ReadAsync<JsonElement>(response, Json, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new ProviderRequestException("Timed out waiting for the VoiceMaker job.", 504);
        }
    }
}
