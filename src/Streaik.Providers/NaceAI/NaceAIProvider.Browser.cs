using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.NaceAI;

internal sealed partial class NaceAIProvider
{
    private const string BrowserPath = "v1/browser/runs";

    private async IAsyncEnumerable<ResponseStreamPart> BrowserAsync(ResponseRequest request, string text, bool hasFiles, JsonElement format,
        Dictionary<string, JsonElement> body, AgentResponses wire, IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (hasFiles) throw new ProviderRequestException("NaceAI browser runs accept text tasks only.", 422);
        ApplySchema(format, "answer_schema", body);
        var id = ReadOption(body, "run_id");
        if (id is null && string.IsNullOrWhiteSpace(text)) id = AgentWireMetadata.Continuation(request, Id, BrowserTool, BrowserReceiptPrefix, "run_id");
        body.Remove("run_id");
        if (id is not null && !NativeVideoMedia.ValidId(id)) throw new ProviderRequestException("Invalid NaceAI browser run ID.");
        if (id is null)
        {
            if (string.IsNullOrWhiteSpace(text) || text.Length > 4000) throw new ProviderRequestException("NaceAI requires a browser task of 1–4000 characters.");
            var value = ReadOption(body, "start_url") ?? text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                .Select(word => word.Trim('<', '>', '(', ')', '"', '\'', ',', '.')).FirstOrDefault(word => word.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
            var start = PublicMediaDelivery.RequirePublicHttpsUri(value ?? "");
            NativeMediaOptions.Set(body, "task", text);
            NativeMediaOptions.Set(body, "start_url", start.AbsoluteUri);
            NativeVideoMedia.Default(body, "allowed_origins", new[] { start.GetLeftPart(UriPartial.Authority) });
            if (body["allowed_origins"] is not { ValueKind: JsonValueKind.Array } origins || origins.GetArrayLength() == 0)
                throw new ProviderRequestException("NaceAI browser runs require an explicit list of allowed origins.");
            foreach (var origin in origins.EnumerateArray())
            {
                var uri = PublicMediaDelivery.RequirePublicHttpsUri(origin.ValueKind == JsonValueKind.String ? origin.GetString()! : "");
                if (uri.AbsolutePath != "/" || uri.Query.Length > 0) throw new ProviderRequestException("NaceAI allowed_origins must contain origins, not URLs with paths or queries.");
            }
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(35));
        var (run, _) = id is null ? await SendJsonAsync(HttpMethod.Post, BrowserPath, body, headers, deadline.Token)
            : await SendJsonAsync(HttpMethod.Get, BrowserPath + "/" + Uri.EscapeDataString(id), null, null, deadline.Token);
        var receivedId = String(run, "id");
        if (!NativeVideoMedia.ValidId(receivedId) || id is not null && id != receivedId) throw new JsonException("NaceAI returned an invalid browser run ID.");
        id = receivedId!;
        var path = BrowserPath + "/" + Uri.EscapeDataString(id);
        var receiptId = BrowserReceiptPrefix + id;
        var arguments = new { run_id = id };
        bool pending = !Terminal(run);
        try
        {
            yield return wire.Created();
            yield return wire.StartTool(new() { Id = receiptId, Name = BrowserTool, ServerLabel = Id, Status = "in_progress",
                Arguments = JsonSerializer.Serialize(arguments, Json) });
            while (pending)
            {
                yield return wire.InProgress(new { run_id = id, browser = Safe(run) });
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), deadline.Token);
                    (run, _) = await SendJsonAsync(HttpMethod.Get, path, null, null, deadline.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                { throw new ProviderRequestException("NaceAI browser run timed out.", 504); }
                if (String(run, "id") != id) throw new JsonException("NaceAI returned a mismatched browser run ID.");
                pending = !Terminal(run);
            }
            run = Safe(run);
            var status = String(run, "status");
            var successful = status is "succeeded" or "partial";
            var metadata = new { run_id = id, status, browser = run };
            // Keep a receipt even on a failed run so it can be inspected without starting a second job.
            var receipt = JsonSerializer.SerializeToElement(metadata, Json);
            yield return wire.EndTool(0, AgentWireMetadata.Activity(Id, receiptId, BrowserTool, receipt, arguments, failed: !successful));
            var answer = Property(run, "answer");
            var output = String(run, "answer_text") ?? (answer.ValueKind switch
            {
                JsonValueKind.String => answer.GetString(), JsonValueKind.Null or JsonValueKind.Undefined => String(Property(run, "outcome"), "reason"),
                _ => answer.GetRawText()
            });
            if (!string.IsNullOrWhiteSpace(output)) foreach (var evt in wire.Text(output)) yield return evt;
            var usage = Property(run, "usage");
            var input = (long)Count(usage, "drex_input_tokens") + Count(usage, "llm_input_tokens");
            var outputTokens = Count(usage, "llm_output_tokens");
            var tokens = input + outputTokens <= int.MaxValue && usage.ValueKind == JsonValueKind.Object
                ? new ResponseUsage { InputTokens = (int)input, OutputTokens = outputTokens, TotalTokens = (int)input + outputTokens } : null;
            yield return successful ? wire.Finished(metadata, tokens) : wire.Failed(metadata, $"NaceAI browser run {status}.", tokens);
        }
        finally
        {
            if (pending && deadline.IsCancellationRequested) await CancelAsync(HttpMethod.Post, path + "/cancel");
        }
    }

    private static bool Terminal(JsonElement run) => String(run, "status") is "succeeded" or "partial" or "failed" or "timed_out" or "cancelled" or "canceled";
    private static int Count(JsonElement usage, string name) => Property(usage, name) is { ValueKind: JsonValueKind.Number } value
        && value.TryGetInt32(out var count) && count >= 0 ? count : 0;
}
