using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class SoynadeRegistration
{
    public static IServiceCollection AddSoynade(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SoynadeProvider.Id, "https://api.soynade.ai/");
        return services.AddProvider<SoynadeProvider>(SoynadeProvider.Id);
    }
}

internal sealed partial class SoynadeProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id, "openai/v1/"), INativeChatOptionsProvider, IChatAudioRoutingProvider,
      IStreamingSpeechProvider, ITranscriptionProvider, INativeAudioTranscriptionProvider
{
    internal const string Id = "soynade", Oolel = "oolel-speech-v1", Voices = "oolel-voices-v3";
    private const int AudioLimit = 50_000_000;
    public bool UsesScopedChatOptions => true;
    public bool IsSpeechModel(string model) => model is Voices or "oolel-voices-v2";
    // Oolel Speech also accepts mixed audio/text chat. Only the transcription surface selects ASR.
    public bool IsTranscriptionModel(string model) => false;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { Length: > 0 } key) yield break;
        await foreach (var model in StaticModelListing.ListAsync(Id, key, ct))
            if (model.Id == Voices) yield return model;
        var catalog = await FetchModelsAsync(key, ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in Array(Property(catalog, "data")))
        {
            if (String(row, "id") is not { Length: > 0 } id || id.StartsWith("oolel-voices-", StringComparison.Ordinal) || !seen.Add(id)) continue;
            foreach (var type in id == Oolel ? new[] { "language", "transcription" } : new[] { "language" })
                yield return new() { Id = id, Type = type, Name = id == Oolel ? "Oolel Speech V1" : String(row, "name") ?? id,
                    OwnedBy = String(row, "owned_by") ?? Id, Created = ProviderModelJson.ReadCreated(row), Tags = ["translate"] };
        }
    }

    private static bool Translation(IReadOnlyDictionary<string, JsonElement> fields)
        => fields.ContainsKey("target_language") || fields.ContainsKey("source_language");

    private static (Dictionary<string, JsonElement> Body, bool Audio) Prepare(ChatCompletionOptions request, bool stream)
    {
        NativeTextTask.Validate(request);
        if (request.Model.StartsWith("oolel-voices-", StringComparison.Ordinal)) throw new ProviderRequestException("Select a Soynade chat model.");
        var body = NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);
        foreach (var name in new[] { "n", "best_of" })
            if (body.TryGetValue(name, out var count) && (count.ValueKind != JsonValueKind.Number || !count.TryGetInt32(out var n) || n != 1))
                throw new ProviderRequestException("Soynade supports one choice.", 422);
        if (body.TryGetValue("modalities", out var modes) && (modes.ValueKind != JsonValueKind.Array || modes.GetArrayLength() != 1
            || modes[0].ValueKind != JsonValueKind.String || !modes[0].ValueEquals("text")))
            throw new ProviderRequestException("Soynade supports text output only.", 422);
        Set(body, "modalities", new[] { "text" });
        var audio = false;
        long bytes = 0;
        foreach (var message in Array(body["messages"]))
        foreach (var part in Array(Property(message, "content")))
        {
            if (String(part, "type") == "text") continue;
            if (String(message, "role") != "user") throw new ProviderRequestException("Audio requires a user message.", 422);
            audio = true;
            var data = String(part, "type") switch
            {
                "input_audio" => String(Property(part, "input_audio"), "data"),
                "audio_url" => String(Property(part, "audio_url"), "url"),
                _ => throw new ProviderRequestException("Soynade accepts only text and audio inputs.", 422)
            };
            if (string.IsNullOrEmpty(data)) throw new ProviderRequestException("Missing audio data.");
            if (data.StartsWith("data:audio/", StringComparison.OrdinalIgnoreCase) && data.IndexOf(";base64,", StringComparison.OrdinalIgnoreCase) is > 0 and var split)
                data = data[(split + 8)..];
            else if (String(part, "type") == "audio_url")
            {
                RequireAudioUrl(data);
                continue; // Hosted sizes and duration are enforced by Soynade, not by fetching the URL locally.
            }
            if (!System.Buffers.Text.Base64.IsValid(data, out var length) || length == 0) throw new ProviderRequestException("Invalid audio data.");
            if ((bytes += length) > AudioLimit) throw new ProviderRequestException("Soynade audio exceeds 50 MB.", 413);
        }
        if (audio && (Translation(body) || body.ContainsKey("system_prompt")))
            throw new ProviderRequestException("Use an audio translation request or an instruction in chat.", 422);
        return (body, audio);
    }

    private static void RequireAudioUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0)
            throw new ProviderRequestException("Expected a hosted audio URL.");
    }

    private async Task<ChatCompletion> TranslateAsync(ChatCompletionOptions request, Dictionary<string, JsonElement> fields,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Model != Oolel || request.Messages.LastOrDefault() is not { Role: "user" } user)
            throw new ProviderRequestException("Text translation requires an Oolel Speech V1 user message.");
        var body = fields.Where(p => p.Key is "source_language" or "target_language" or "temperature" or "system_prompt").ToDictionary();
        if (StringOption(body, "target_language") is not (null or "fr" or "en" or "wo")) throw new ProviderRequestException("Unsupported translation target.", 422);
        Set(body, "text", NativeTextTask.Text(user.Content));
        if (!body.ContainsKey("system_prompt") && request.Messages.LastOrDefault(m => m.Role is "system" or "developer") is { } system)
            Set(body, "system_prompt", NativeTextTask.Text(system.Content));
        using var client = CreateClient();
        var raw = await NativeHttp.PostAsync<object, JsonElement>(client, "v1/translations", body, ChatAuth(), headers, Json, ct);
        var result = NativeTextTask.Result(request.Model, Id, String(raw, "translated_text") ?? throw new JsonException("Missing translation."), raw);
        if (NativeUsage(raw) is { } usage) result.Usage = usage.Deserialize<ChatCompletionUsage>(Json);
        return result;
    }

    // Read the original counters before deserializing: absent integer properties otherwise become zero.
    // No audio-prompt seconds field is documented, so a token-only subtotal is not a request cost.
    private static decimal? Price(JsonElement raw, string model, bool audio)
    {
        if (model != Oolel || audio) return null;
        var usage = Property(raw, "usage");
        var input = Property(usage, "prompt_tokens");
        var output = Property(usage, "completion_tokens");
        return input.ValueKind == JsonValueKind.Number && input.TryGetInt64(out var i) && i >= 0 &&
            output.ValueKind == JsonValueKind.Number && output.TryGetInt64(out var o) && o >= 0
            ? i * 0.0000015m + o * 0.000006m : null;
    }

    private HttpRequestMessage ChatPost(Dictionary<string, JsonElement> body, IReadOnlyDictionary<string, string> headers, bool stream)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(body, Json);
        if (bytes.Length > 70_000_000) throw new ProviderRequestException("Soynade chat exceeds 70 MB.", 413);
        var post = NativeHttp.Post(ChatEndpointPath, body, ChatAuth(), headers, Json, stream ? "text/event-stream" : "application/json");
        post.Content?.Dispose();
        post.Content = new ByteArrayContent(bytes) { Headers = { ContentType = new("application/json") } };
        return post;
    }

    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (body, audio) = Prepare(request, false);
        if (Translation(body) || body.ContainsKey("system_prompt")) return await TranslateAsync(request, body, headers, ct);
        using var client = CreateClient();
        using var post = ChatPost(body, headers, false);
        using var response = await NativeHttp.SendAsync(client, post, ct);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var result = raw.Deserialize<ChatCompletion>(Json) ?? throw new JsonException("Missing Soynade completion.");
        ReportedProviderCost.RemoveEcho(result, response);
        result.MetadataExtensions = ReportedProviderCost.Attach(result.MetadataExtensions, Price(raw, request.Model, audio));
        return result;
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var (body, audio) = Prepare(request, true);
        if (Translation(body) || body.ContainsKey("system_prompt"))
        {
            yield return NativeTextTask.Completed(await TranslateAsync(request, body, headers, ct));
            yield break;
        }
        using var client = CreateClient();
        using var post = ChatPost(body, headers, true);
        using var response = await NativeHttp.SendAsync(client, post, ct);
        await foreach (var raw in NativeHttp.ReadSseAsync<JsonElement>(response, Json, _ => false, ct))
        {
            if (raw.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null)
            {
                yield return new() { Choices = [], AdditionalProperties = new() { ["error"] = error } };
                yield break;
            }
            var part = raw.Deserialize<ChatCompletionUpdate>(Json) ?? throw new JsonException("Missing Soynade event.");
            ReportedProviderCost.RemoveEcho(part, response);
            part.AdditionalProperties = ReportedProviderCost.Chat(part.AdditionalProperties, Price(raw, request.Model, audio));
            yield return part;
        }
    }
}
