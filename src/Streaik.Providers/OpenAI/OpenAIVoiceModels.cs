using System.Text.RegularExpressions;

namespace Streaik.Providers.OpenAI;

public static partial class OpenAIVoiceModels
{
    public enum Surface { Realtime, Live }

    // https://developers.openai.com/api/docs/guides/realtime-conversations#voice-options
    private static readonly string[] Realtime = ["alloy", "ash", "ballad", "cedar", "coral", "echo", "marin", "sage", "shimmer", "verse"];
    // The Live create-session reference includes the Realtime voices as well as the multilingual voices
    // in https://developers.openai.com/api/docs/guides/live-conversations#voice-options.
    private static readonly string[] Live = [.. Realtime, "aabha", "bailin", "beacon", "bossa", "brise", "calandria", "cinder",
        "compas", "delta", "destello", "flitz", "gleam", "halo", "harema", "hornero", "juni", "lino", "luciernaga",
        "meridian", "nader", "nira", "noeul", "nuri", "orkun", "pearl", "quartz", "ripple", "sandeul", "senda", "shida",
        "sillage", "stone", "tanyang", "tempo", "vesper", "willow", "yaz", "yomna"];

    [GeneratedRegex(@"-[0-9]{4}-[0-9]{2}-[0-9]{2}\z")]
    private static partial Regex SnapshotSuffix();

    private static (Surface Surface, string[] Voices)? Find(string model) => model switch
    {
        // This mini Realtime snapshot has already shut down. Don't give it shortcuts even if a stale listing includes it.
        "gpt-realtime-mini-2025-10-06" => null,
        _ => SnapshotSuffix().Replace(model, "") switch
        {
            "gpt-realtime" or "gpt-realtime-mini" or "gpt-realtime-1.5" or "gpt-realtime-2" or "gpt-realtime-2.1" or "gpt-realtime-2.1-mini" => (Surface.Realtime, Realtime),
            "gpt-live-1.1" or "gpt-live-1.2" => (Surface.Live, Live),
            _ => null
        }
    };

    internal static IEnumerable<(string Id, string Name)> List(string model)
    {
        if (Find(model) is not { } entry) yield break;
        foreach (var voice in entry.Voices)
            yield return (voice, voice switch { "compas" => "Compás", "luciernaga" => "Luciérnaga", _ => char.ToUpperInvariant(voice[0]) + voice[1..] });
    }

    public static (string Model, string Voice, Surface Surface)? Alias(string model)
    {
        var slash = model.IndexOf('/');
        if (slash < 0 || Find(model[..slash]) is not { } entry) return null;
        var voice = model[(slash + 1)..];
        return entry.Voices.Contains(voice, StringComparer.Ordinal) ? (model[..slash], voice, entry.Surface) : null;
    }

    internal static (string Model, string Voice, Surface Surface)? Resolve(string model, Surface surface)
    {
        var slash = model.IndexOf('/');
        if (slash < 0 || Find(model[..slash]) is null) return null;
        return Alias(model) is { } alias && alias.Surface == surface ? alias
            : throw new ProviderRequestException("This OpenAI voice slug is not available on the selected endpoint.", 422);
    }
}
