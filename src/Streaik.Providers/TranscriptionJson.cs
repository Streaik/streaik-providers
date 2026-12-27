using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal static class TranscriptionJson
{
    public static JsonElement? Usage(JsonElement response) => MediaHttp.NativeUsage(response);

    public static IEnumerable<TranscriptionSegment> Timings(JsonElement entries, string textField)
    {
        foreach (var entry in Array(entries))
            if (String(entry, textField) is { } text && Seconds(entry, "start") is { } start && Seconds(entry, "end") is { } end && end >= start)
                yield return new() { Text = text, StartSecond = start, EndSecond = end };
    }

    private static double? Seconds(JsonElement value, string name) => Property(value, name) is { ValueKind: JsonValueKind.Number } number
        && number.TryGetDouble(out var seconds) && double.IsFinite(seconds) && seconds >= 0 ? seconds : null;
}
