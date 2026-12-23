using System.Text.Json;
using Streaik.Responses;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class AmpProvider
{
    private sealed class Turn(long cursor, string? messageId)
    {
        private readonly List<(string Id, JsonElement Snapshot)> transcript = [];
        private bool working;
        private bool cancelled;
        private bool truncated;
        public long StartCursor { get; } = cursor;
        public long Cursor { get; private set; } = cursor;
        public string? MessageId { get; private set; } = messageId;
        public bool Entered { get; private set; }
        public bool OtherUserMessage { get; private set; }
        public string? State { get; private set; }
        public bool Ready { get; set; }
        public bool Archived { get; private set; }
        public JsonElement[] Approvals { get; private set; } = [];
        public IEnumerable<JsonElement> Messages => transcript.Select(item => item.Snapshot).Where(message => String(message, "role") == "assistant");

        public void ApprovalsSubmitted()
        {
            State = null;
            Approvals = [];
        }

        public string? TerminalStatus => Archived ? "archived" : truncated ? "transcript_truncated"
            : cancelled || Messages.Any(m => String(m, "stopReason") == "cancelled") ? "cancelled"
            : Entered && State == "error" ? "error"
            : Entered && State == "idle" && (working || Messages.Any(m => String(m, "stopReason") == "end_turn")) ? "completed" : null;

        public void Apply(JsonElement frame)
        {
            var type = String(frame, "type");
            if (type is "message" or "cancelled" or "transcript_truncated" or "ready")
            {
                var sequence = Number(frame, "cursor") ?? throw new JsonException("Amp returned an invalid event cursor.");
                if (type != "ready" && sequence <= Cursor) return;
                Cursor = Math.Max(sequence, Cursor);
            }
            switch (type)
            {
                case "ready": Ready = true; break;
                case "archived": Archived = true; break;
                case "cancelled": cancelled = Entered; break;
                case "agent_state":
                    State = String(frame, "state");
                    working |= Entered && State == "working";
                    break;
                case "approvals":
                    if (Property(frame, "approvals") is not { ValueKind: JsonValueKind.Array } approvals)
                        throw new JsonException("Amp returned an invalid approval snapshot.");
                    Approvals = approvals.EnumerateArray().ToArray();
                    break;
                case "transcript_truncated":
                    var from = String(frame, "fromMessageID");
                    var position = transcript.FindIndex(item => item.Id == from);
                    if (from == MessageId || Entered && position < 0)
                    {
                        truncated = true;
                        transcript.Clear();
                    }
                    else if (position >= 0) transcript.RemoveRange(position, transcript.Count - position);
                    break;
                case "message":
                    var message = Property(frame, "message");
                    if (String(message, "messageID") is not { Length: > 0 } id)
                        throw new JsonException("Amp returned a message without an ID.");
                    if (String(message, "role") == "user")
                    {
                        if (!Entered && (MessageId == id || MessageId is null && NativeId(id, "M-")))
                        {
                            MessageId = id;
                            Entered = true;
                        }
                        else if (!Entered) OtherUserMessage = true;
                    }
                    if (!Entered) break;
                    var index = transcript.FindIndex(item => item.Id == id);
                    if (index < 0) transcript.Add((id, message));
                    else transcript[index] = (id, message);
                    break;
            }
        }
    }

    // The basic text block matches Amp's published SDK TextContent. Everything else in
    // the External API's open-ended transcript content is intentionally left unmapped.
    private static string Text(JsonElement message, string key)
        => Redact(string.Concat(Array(Property(message, "content")).Where(block => String(block, "type") == "text")
            .Select(block => String(block, "text"))), key);

    private static ResponseUsage? Usage(IEnumerable<JsonElement> messages, string key)
    {
        var records = messages.Select(message => Property(message, "usage")).Where(usage => usage.ValueKind == JsonValueKind.Object).ToArray();
        if (records.Length == 0) return null;
        var read = Count("cacheReadInputTokens");
        var write = Count("cacheCreationInputTokens");
        var input = SumTokens(Count("inputTokens"), read, write);
        var output = Count("outputTokens");
        return new ResponseUsage { InputTokens = input, OutputTokens = output, TotalTokens = SumTokens(input, output),
            InputTokensDetails = read is not null || write is not null ? new() { CachedTokens = read, CacheWriteTokens = write } : null,
            Raw = Element(records.Select(usage => Safe(usage, key)).ToArray()) };

        int? Count(string field)
        {
            var counts = records.Select(usage => Number(usage, field)).OfType<long>().ToArray();
            return counts.Length == 0 ? null : (int)Math.Min(int.MaxValue, counts.Sum(count => Math.Min(int.MaxValue, count)));
        }
    }
}
