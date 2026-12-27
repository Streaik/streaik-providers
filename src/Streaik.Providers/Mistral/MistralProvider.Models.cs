using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Mistral;

internal sealed partial class MistralProvider
{
    internal const string Medium35Model = "mistral-medium-3-5";
    internal const string Medium35DottedAlias = "mistral-medium-3.5";

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var key = ConfiguredApiKey();
        if (string.IsNullOrWhiteSpace(key)) yield break;
        var result = await FetchModelsAsync(key, ct);
        if (Property(result, "data") is not { ValueKind: JsonValueKind.Array } data) throw new JsonException("Mistral did not return a model list.");
        // Prefer the dashed spelling only when it is available to this caller.
        var hasMedium35Model = data.EnumerateArray().Any(item =>
            string.Equals(String(item, "id"), Medium35Model, StringComparison.OrdinalIgnoreCase)
            && Property(item, "active").ValueKind != JsonValueKind.False);
        var speech = new List<Model>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in data.EnumerateArray())
        {
            if (String(item, "id") is not { Length: > 0 } id || id.StartsWith("agent/", StringComparison.OrdinalIgnoreCase)
                || Property(item, "active").ValueKind == JsonValueKind.False
                || (hasMedium35Model && string.Equals(id, Medium35DottedAlias, StringComparison.OrdinalIgnoreCase))
                || !seen.Add(id)) continue;
            // Restrict discovery and voice expansion without changing which IDs can be routed to speech.
            var isSpeech = IsSpeechModel(id);
            if (isSpeech && id is not ("voxtral-mini-tts-3-0" or "voxtral-mini-tts-3-1")) continue;
            var realtime = IsRealtimeSpeech(id) || IsRealtimeTranscription(id);
            var type = isSpeech ? "speech" : IsTranscriptionModel(id) || IsRealtimeTranscription(id) ? "transcription"
                : id.Contains("embed", StringComparison.OrdinalIgnoreCase) ? "embedding" : "language";
            var model = new Model { Id = id, Name = String(item, "name") ?? id, OwnedBy = "Mistral", Type = type,
                Description = String(item, "description"), Tags = realtime ? ["realtime"] : null,
                Created = AudioCount(item, "created"), ContextWindow = Property(item, "max_context_length") is { ValueKind: JsonValueKind.Number } context
                    && context.TryGetInt32(out var size) ? size : null };
            if (isSpeech) speech.Add(model);
            yield return model;
        }
        if (speech.Count == 0) yield break;
        await foreach (var voice in VoiceCatalogAsync(ct))
        {
            var label = voice.DisplayName;
            foreach (var model in speech)
            {
                var id = $"{model.Id}/{voice.Slug}";
                if (seen.Add(id)) yield return new() { Id = id, Name = $"{model.Name} {label}", OwnedBy = "Mistral", Type = "speech", Tags = ["voice"],
                    Description = $"{model.Name} with the {label} voice preset." };
            }
        }
    }

    private async Task<Voice?> FindVoiceAsync(string slug, CancellationToken ct)
    {
        await foreach (var voice in VoiceCatalogAsync(ct))
            if (string.Equals(voice.Slug, slug, StringComparison.OrdinalIgnoreCase)) return voice;
        return null;
    }

    private async IAsyncEnumerable<Voice> VoiceCatalogAsync([EnumeratorCancellation] CancellationToken ct)
    {
        const int pageSize = 100;
        using var client = CreateClient();
        var auth = Bearer(ApiKey());
        for (var offset = 0; ;)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"audio/voices?limit={pageSize}&offset={offset}");
            auth(request.Headers);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode) yield break; // Voice listing permissions can differ from model/synthesis permissions.
            var root = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
            if (Property(root, "items") is not { ValueKind: JsonValueKind.Array } items || items.GetArrayLength() == 0) yield break;
            foreach (var item in items.EnumerateArray())
                if (String(item, "id") is { Length: > 0 } id && String(item, "slug") is { Length: > 0 } slug
                    && slug.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.')) yield return new(id, slug, String(item, "name"));
            offset += items.GetArrayLength();
            if (items.GetArrayLength() < pageSize || AudioCount(root, "total") is > 0 and var total && offset >= total) yield break;
        }
    }

    private sealed record Voice(string Id, string Slug, string? Name)
    {
        internal string DisplayName
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(Name)) return Name.Trim();
                var words = Slug.Split(['_', '-'], StringSplitOptions.RemoveEmptyEntries);
                return words.Length == 0 ? Slug : string.Join(' ', words.Select(word => char.ToUpperInvariant(word[0]) + word[1..]));
            }
        }
    }
}
