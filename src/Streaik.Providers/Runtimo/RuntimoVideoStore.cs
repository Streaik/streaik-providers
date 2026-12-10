using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Streaik.Vercel.Models;

namespace Streaik.Providers.Runtimo;

// Runtimo's video call returns the completed media, not a pollable upstream ID.
// Retain the receipt locally without putting media or credentials in the gateway reference.
internal sealed class RuntimoVideoStore(TimeProvider clock)
{
    private const int Capacity = 96 * 1024 * 1024;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
    private readonly object gate = new();
    private long size;

    internal sealed record Media(string Data, string Mime);
    internal sealed record Completed(Media[] Media, JsonElement Native, IReadOnlyList<object> Warnings, HeaderResponseData Response);
    private sealed record Entry(byte[] Owner, Completed Result, DateTimeOffset Expires, long Size);

    internal string Save(string key, Completed result)
    {
        var id = Guid.NewGuid().ToString("N");
        var weight = 1024L + 2L * result.Native.GetRawText().Length + result.Media.Sum(media => 2L * (media.Data.Length + media.Mime.Length));
        if (weight > Capacity) throw new ProviderRequestException("Runtimo video result is too large to retain.", 413);
        var owner = Fingerprint(key);
        lock (gate)
        {
            var now = clock.GetUtcNow();
            Prune(now);
            while (size + weight > Capacity) Remove(entries.MinBy(pair => pair.Value.Expires).Key);
            entries.Add(id, new(owner, result, now + Lifetime, weight));
            size += weight;
        }
        return id;
    }

    internal Completed Read(string id, string key)
    {
        var owner = Fingerprint(key);
        lock (gate)
        {
            Prune(clock.GetUtcNow());
            if (entries.TryGetValue(id, out var entry) && CryptographicOperations.FixedTimeEquals(owner, entry.Owner)) return entry.Result;
        }
        throw new ProviderRequestException("Runtimo video result is unavailable or expired.", 404);
    }

    private void Prune(DateTimeOffset now)
    {
        foreach (var expired in entries.Where(pair => pair.Value.Expires <= now).Select(pair => pair.Key).ToArray()) Remove(expired);
    }
    private void Remove(string id) { if (entries.Remove(id, out var entry)) size -= entry.Size; }
    private static byte[] Fingerprint(string key) => SHA256.HashData(Encoding.UTF8.GetBytes(key));
}
