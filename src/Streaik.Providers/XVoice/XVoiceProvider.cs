using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.XVoice;

public static class XVoiceRegistration
{
    public static IServiceCollection AddXVoice(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, XVoiceProvider.Id, "https://api.xvoice.dev/v1/");
        return services.AddProvider<XVoiceProvider>(XVoiceProvider.Id);
    }
}

internal sealed partial class XVoiceProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, ISpeechProvider, IStreamingSpeechEventsProvider,
        ITranscriptionProvider, IStreamingTranscriptionProvider, INativeAudioTranscriptionProvider
{
    internal const string Id = "xvoice";

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { Length: > 0 } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = clients.CreateClient(Id);
        var auth = NativeHttp.Bearer(key);
        var models = await NativeHttp.GetAsync<JsonElement>(client, "models", auth, ct);
        foreach (var item in Array(Property(models, "data")))
        {
            if (String(item, "id") is not { Length: > 0 } model || String(item, "type") is not ("tts" or "stt")) continue;
            var speech = String(item, "type") == "tts";
            var tags = Texts(item, "capabilities").Concat(Texts(item, "supported_languages"))
                .Concat(Fields(item, "status")).Concat(Fields(item, "public_version").Select(version => "version:" + version)).ToArray();
            yield return Row();
            if (!speech) continue;
            var voices = await NativeHttp.GetAsync<JsonElement>(client, $"voices?model={Uri.EscapeDataString(model)}", auth, ct);
            foreach (var voice in Array(Property(voices, "data")))
                if (String(voice, "id") is { Length: > 0 } voiceId) yield return Row(voiceId, voice);

            Model Row(string? voiceId = null, JsonElement voice = default)
            {
                var name = String(item, "name") ?? model;
                var description = String(item, "description");
                if (Property(item, "speech_options") is { ValueKind: JsonValueKind.Object } options)
                    description = $"{description} speech_options: {NativeMediaOptions.SafeResult(options, key).GetRawText()}".Trim();
                if (voiceId is not null)
                    description = $"{description} Voice: {NativeMediaOptions.SafeResult(voice, key).GetRawText()}".Trim();
                return new() { Id = voiceId is null ? model : $"{model}/{voiceId}", Name = voiceId is null ? name : $"{name} / {String(voice, "name") ?? voiceId}",
                    Type = speech ? "speech" : "transcription", Created = ProviderModelJson.ReadCreated(item), OwnedBy = String(item, "owned_by") ?? Id,
                    Description = description, Tags = tags.Concat(Fields(voice, "gender", "locale", "status")).Concat(Texts(voice, "languages")).Distinct().ToArray() };
            }
        }
    }

    private static IEnumerable<string> Texts(JsonElement value, string name)
        => Array(Property(value, name)).Where(field => field.ValueKind == JsonValueKind.String).Select(field => field.GetString()!);

    private static IEnumerable<string> Fields(JsonElement value, params string[] names)
        => names.Select(name => String(value, name)).OfType<string>();

    internal async Task<string?> ResolveModelTypeAsync(string model, CancellationToken ct)
    {
        var (native, voice) = ParseModel(model, allowVoice: true);
        using var client = clients.CreateClient(Id);
        var list = await NativeHttp.GetAsync<JsonElement>(client, "models", NativeHttp.Bearer(RequiredKey(credentials, Id)), ct);
        foreach (var item in Array(Property(list, "data")))
            if (String(item, "id") == native)
                return String(item, "type") switch { "tts" => "speech", "stt" when voice is null => "transcription",
                    _ => throw new ProviderRequestException("This xVoice model does not support a chat audio turn.", 422) };
        throw new ProviderRequestException("Unknown xVoice model.", 404);
    }

    private static (string Model, string? Voice) ParseModel(string model, bool allowVoice)
    {
        var pieces = model.Split('/');
        if (pieces.Length > (allowVoice ? 2 : 1) || pieces.Any(string.IsNullOrWhiteSpace))
            throw new ProviderRequestException(allowVoice ? "Select an xVoice speech model or model/voice." : "Select an xVoice transcription model.");
        return (pieces[0], pieces.Length == 2 ? pieces[1] : null);
    }

    private static string? Field(Dictionary<string, JsonElement> fields, string name)
        => fields.TryGetValue(name, out var value) && value.ValueKind != JsonValueKind.Null
            ? value.ValueKind == JsonValueKind.String ? value.GetString() : throw new ProviderRequestException($"xVoice {name} must be a string.") : null;

    private static async IAsyncEnumerable<(JsonElement Raw, string? Type)> Events(HttpResponseMessage response, string key,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var (name, data) in NativeHttp.ReadNamedSseAsync(response, ct))
        {
            if (data == "[DONE]") yield break;
            var raw = NativeMediaOptions.SafeResult(JsonSerializer.Deserialize<JsonElement>(data), key);
            yield return (raw, String(raw, "type") ?? name);
        }
    }

    private static long? Count(JsonElement value, string name)
        => Property(value, name) is { ValueKind: JsonValueKind.Number } number && number.TryGetInt64(out var count) ? count : null;
}
