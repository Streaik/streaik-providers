using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.Responses;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class BrowserUseProvider
{
    private sealed class RunEvents(Guid run)
    {
        private long after;
        private bool unavailable;
        private readonly HashSet<string> completedCalls = new(StringComparer.Ordinal);
        internal Guid? BrowserId { get; private set; }

        internal async IAsyncEnumerable<ResponseMcpCallItem> ReadAsync(HttpClient client, string key, bool includeOutput,
            [EnumeratorCancellation] CancellationToken ct)
        {
            if (unavailable) yield break;
            while (true)
            {
                JsonElement page;
                try
                {
                    page = await SendAsync(client, key, HttpMethod.Get,
                        $"runs/{run:D}/events?after={after}&limit=200&include_output={(includeOutput ? "true" : "false")}", ct);
                }
                catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.TooManyRequests)
                {
                    // Event access can be disabled independently of run result access. On rate limits keep the cursor.
                    unavailable = ex.StatusCode == HttpStatusCode.Forbidden;
                    yield break;
                }
                var last = after;
                foreach (var item in Array(Property(page, "events")).OrderBy(item => Number(Property(item, "id"))))
                {
                    if (Number(Property(item, "id")) is not { } eventId || eventId <= last || ReadId(item, "runId") != run) continue;
                    last = eventId;
                    var data = Property(item, "data");
                    var type = String(item, "type");
                    if (type is "browser.ready" or "browser.reattached" or "browser.released")
                    {
                        var browser = ReadId(data, "browser_session_id");
                        BrowserId = browser ?? BrowserId;
                        if (includeOutput)
                            yield return AgentWireMetadata.Activity(Id, $"browseruse-event-{run:N}-{eventId}", type.Replace('.', '_'),
                                JsonSerializer.SerializeToElement(new { browserId = browser, status = Safe(Property(data, "status"), key) }, Json));
                        continue;
                    }
                    // Browser Use activity snapshots as consumed by AIHappey. Never turn a provider event into a client tool request.
                    var part = Property(data, "part");
                    var state = Property(part, "state");
                    var status = String(state, "status");
                    if (!includeOutput || type != "core.event" || String(part, "type") != "tool" || status is not ("completed" or "failed" or "error")) continue;
                    var nativeId = String(state, "callID") ?? String(state, "callId") ?? String(part, "id");
                    if (nativeId is not null && !completedCalls.Add(nativeId)) continue;
                    var name = String(part, "tool");
                    if (name is not { Length: > 0 and <= 64 } || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') || name == SessionTool)
                        name = "browseruse_tool";
                    var failed = status is "failed" or "error";
                    var output = failed ? Property(state, "error") : Property(state, "output");
                    if (output.ValueKind == JsonValueKind.Undefined) output = Property(state, "result");
                    var input = Property(state, "input");
                    object? arguments = input.ValueKind switch
                    {
                        JsonValueKind.Object => Safe(input, key),
                        JsonValueKind.Null or JsonValueKind.Undefined => null,
                        _ => new { input = Safe(input, key) }
                    };
                    yield return AgentWireMetadata.Activity(Id, $"browseruse-event-{run:N}-{eventId}", name,
                        output.ValueKind == JsonValueKind.Undefined ? JsonSerializer.SerializeToElement(new { status }, Json) : Safe(output, key),
                        arguments, failed);
                }
                var previous = after;
                after = Math.Max(last, Number(Property(page, "nextAfter")) ?? previous);
                if (Property(page, "hasMore").ValueKind != JsonValueKind.True || after <= previous) yield break;
            }
        }
    }

    private static long? Number(JsonElement value) => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;
}
