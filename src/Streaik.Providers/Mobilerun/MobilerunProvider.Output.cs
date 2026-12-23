using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class MobilerunProvider
{
    private sealed record TurnMark(string? Baseline = null, bool AwaitingAdmission = false,
        int TextLength = 0, string? TextHash = null, int ReasoningLength = 0, string? ReasoningHash = null,
        string[]? Tools = null, string[]? Decided = null);

    private sealed class TurnOutput(AgentResponses wire, string key, TurnMark mark)
    {
        private readonly Channel text = new(mark.TextLength, mark.TextHash);
        private readonly Channel reasoning = new(mark.ReasoningLength, mark.ReasoningHash);
        private readonly HashSet<string> tools = new(mark.Tools ?? [], StringComparer.Ordinal);
        private readonly Dictionary<string, string> names = new(StringComparer.Ordinal);

        internal IEnumerable<ResponseStreamPart> Project(JsonElement frame)
        {
            var type = String(frame, "type");
            if (type is "text-delta" or "reasoning-delta")
            {
                if (String(frame, "delta") is not { } delta) throw new JsonException("Mobilerun returned an invalid delta.");
                var target = type == "text-delta" ? text : reasoning;
                target.Raw.Append(delta);
                return Flush(target, type == "reasoning-delta", final: false);
            }
            if (String(frame, "toolCallId") is { Length: > 0 and <= 200 } id && !id.Contains(key, StringComparison.Ordinal))
            {
                if (type == "tool-input-available" && String(frame, "toolName") is { } tool && tool is not ("hitl-approval" or "question"))
                    names[id] = tool;
                if (type is "tool-output-available" or "tool-output-error" && names.TryGetValue(id, out var name) && tools.Add(id))
                    return wire.Tool(AgentWireMetadata.Activity(Id, "mobilerun-tool-" + id, Redact(name, key), Safe(frame, key), failed: type == "tool-output-error"));
            }
            // Preserve provider events that have no direct Responses equivalent without duplicating raw text deltas.
            return type is null or "text-start" or "text-end" or "reasoning-start" or "reasoning-end" ? []
                : [wire.InProgress(new { @event = Safe(frame, key) }, includeOutput: false)];
        }

        internal IEnumerable<ResponseStreamPart> Recover(JsonElement history)
        {
            var parts = HistoryParts(history).ToArray();
            foreach (var part in RecoverChannel(text, "text", false)) yield return part;
            foreach (var part in RecoverChannel(reasoning, "reasoning", true)) yield return part;
            foreach (var tool in parts)
            {
                if (String(tool, "type") is not { } kind || !kind.StartsWith("tool-", StringComparison.Ordinal)
                    || kind is "tool-hitl-approval" or "tool-question" || String(tool, "state") is not ("output-available" or "output-error")
                    || String(tool, "toolCallId") is not { Length: > 0 and <= 200 } id || id.Contains(key, StringComparison.Ordinal) || !tools.Add(id)) continue;
                foreach (var part in wire.Tool(AgentWireMetadata.Activity(Id, "mobilerun-tool-" + id, Redact(kind[5..], key), Safe(tool, key),
                    failed: String(tool, "state") == "output-error"))) yield return part;
            }

            IEnumerable<ResponseStreamPart> RecoverChannel(Channel channel, string kind, bool reason)
            {
                var full = string.Concat(parts.Where(p => String(p, "type") == kind).Select(p => String(p, "text")));
                if (full.Length == 0) return [];
                // Only append if this is a continuation of what the client saw. Never append a conflicting snapshot.
                var visible = AgentWireMetadata.VisibleText(full, key, true);
                if (!channel.Matches(visible) || !visible.StartsWith(channel.Visible, StringComparison.Ordinal)) return [];
                channel.Raw.Clear().Append(full);
                return Flush(channel, reason, final: true);
            }
        }

        internal IEnumerable<ResponseStreamPart> Close()
        {
            foreach (var part in Flush(text, false, final: true)) yield return part;
            foreach (var part in Flush(reasoning, true, final: true)) yield return part;
            if (text.Index is { } t)
                foreach (var part in wire.EndText(t, text.Visible[text.CheckpointLength..])) yield return part;
            if (reasoning.Index is { } r)
                foreach (var part in wire.EndReasoning(r, reasoning.Visible[reasoning.CheckpointLength..])) yield return part;
        }

        internal TurnMark Checkpoint(string? baseline, bool awaitingAdmission)
        {
            var (tl, th) = text.Checkpoint();
            var (rl, rh) = reasoning.Checkpoint();
            return new(baseline, awaitingAdmission, tl, th, rl, rh, [.. tools]);
        }

        private IEnumerable<ResponseStreamPart> Flush(Channel channel, bool reason, bool final)
        {
            var visible = AgentWireMetadata.VisibleText(channel.Raw.ToString(), key, final);
            if (!channel.Matches(visible) || !visible.StartsWith(channel.Visible, StringComparison.Ordinal)) yield break;
            var offset = Math.Max(channel.Visible.Length, channel.CheckpointLength);
            channel.Visible = visible;
            if (visible.Length == offset) yield break;
            if (channel.Index is null)
            {
                channel.Index = wire.NextIndex;
                if (reason) yield return wire.StartReasoning();
                else foreach (var part in wire.StartText()) yield return part;
            }
            yield return reason ? wire.ReasoningDelta(channel.Index.Value, visible[offset..]) : wire.TextDelta(channel.Index.Value, visible[offset..]);
        }

        private sealed class Channel(int length, string? hash)
        {
            internal int CheckpointLength => length;
            internal StringBuilder Raw { get; } = new();
            internal string Visible { get; set; } = "";
            internal int? Index { get; set; }
            private bool matched = length == 0;
            internal bool Matches(string value) => matched || (matched = value.Length >= length && Hash(value[..length]) == hash);
            internal (int, string?) Checkpoint() => Visible.Length > length ? (Visible.Length, Hash(Visible)) : (length, hash);
            private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
        }
    }
}
