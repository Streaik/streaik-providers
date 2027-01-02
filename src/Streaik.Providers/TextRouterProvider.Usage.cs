using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal abstract partial class RouterChatTransport
{
    protected sealed record Receipt(decimal? Cost, JsonElement Counts, JsonObject Evidence);

    protected virtual JsonElement MessageReceipt(JsonElement delta) => this is PowerspringProvider ? Property(delta, "usage") : default;

    // Echoed application metadata is not evidence of settlement. Reserve the gateway cost for the receipt.
    private JsonElement TrustedMetadata(JsonElement raw)
    {
        if (this is not (StatelessTextRouterProvider or EndpointRouterProvider or AuroraProvider or SoniloProvider)) return raw;
        if (this is StatelessTextRouterProvider && String(raw, "type") is { } type)
        {
            var key = type == "message_start" ? "message" : "response";
            var gateway = Property(Property(Property(raw, key), "metadata"), "gateway");
            if (Property(gateway, "cost").ValueKind != JsonValueKind.Undefined)
            {
                var frame = JsonObject.Create(raw)!;
                frame[key]!["metadata"]!["gateway"]!.AsObject().Remove("cost");
                raw = JsonSerializer.SerializeToElement(frame, Json);
            }
        }
        if (Property(Property(Property(raw, "metadata"), "gateway"), "cost").ValueKind == JsonValueKind.Undefined) return raw;
        var clean = JsonObject.Create(raw)!;
        clean["metadata"]!["gateway"]!.AsObject().Remove("cost");
        return JsonSerializer.SerializeToElement(clean, Json);
    }

    protected virtual Task<Receipt> TextReceiptAsync(HttpResponseMessage response, JsonElement raw, string path,
        bool stream, JsonElement counts, CancellationToken ct) => ReceiptAsync(response, ct, counts);

    protected async Task<Receipt> ReceiptAsync(HttpResponseMessage response, CancellationToken ct, JsonElement counts = default)
    {
        string? Header(string name) => response.Headers.TryGetValues(name, out var values) && values.ToArray() is [var value]
            && value.Length is > 0 and <= 256 && !value.Contains(ApiKey(), StringComparison.Ordinal) ? value : null;
        var evidence = new JsonObject();
        if (this is PowerspringProvider)
        {
            var value = String(counts, "cost") ?? Header(PowerspringProvider.CostHeader);
            if (value is not null && ReportedProviderCost.Amount(JsonSerializer.SerializeToElement(value)) is not null) evidence["cost"] = value;
            return new(null, default, evidence);
        }

        var hop = this is HopscotchLabsProvider;
        if (hop && Header("x-hopscotch-served-by") is { } served) evidence["served_by"] = served;
        if (counts.ValueKind == JsonValueKind.Object) evidence["stream_usage"] = Copy(counts);
        var id = Header(hop ? HopscotchLabsProvider.RequestId : "x-request-id");
        return await LookupReceiptAsync(id, ct, counts, evidence);
    }

    protected async Task<Receipt> LookupReceiptAsync(string? id, CancellationToken ct, JsonElement counts, JsonObject evidence)
    {
        var hop = this is HopscotchLabsProvider;
        if (string.IsNullOrWhiteSpace(id) || id is "." or "..") return new(null, counts, evidence);
        evidence["request_id"] = id;
        var record = await LookupAsync(id, hop, ct);
        var usage = Property(record, "usage");
        if (usage.ValueKind == JsonValueKind.Object)
        {
            // The chat bridge reserves usage for the original protocol counters (including modality splits).
            evidence["billed_usage"] = Copy(usage);
            if (counts.ValueKind != JsonValueKind.Object) counts = usage;
        }
        if (!hop)
        {
            if (Property(record, "is_estimated") is { ValueKind: JsonValueKind.True or JsonValueKind.False } estimated)
                evidence["is_estimated"] = estimated.GetBoolean();
            return new(ReportedProviderCost.Amount(Property(record, "charge")), counts, evidence);
        }
        var charge = Property(record, "charge");
        if (String(charge, "rate_revision_id") is { } revision) evidence["rate_revision_id"] = revision;
        if (String(charge, "note") is { } note) evidence["note"] = note;
        foreach (var flag in new[] { "paid_from_allowance", "served_on_own_key" })
            if (Property(record, flag).ValueKind == JsonValueKind.True) evidence[flag] = true;
        decimal? cost = !evidence.ContainsKey("paid_from_allowance") && !evidence.ContainsKey("served_on_own_key")
            && String(charge, "currency") == "USD" && Property(charge, "amount_micros") is { ValueKind: JsonValueKind.Number } micros
            && micros.TryGetInt64(out var amount) && amount >= 0 ? amount / 1_000_000m : null;
        return new(cost, counts, evidence);
    }

    private async Task<JsonElement> LookupAsync(string id, bool hop, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(2));
        using var client = CreateClient();
        var path = (hop ? "usage/" : "requests/") + Uri.EscapeDataString(id);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, path);
                ChatAuth()(request.Headers);
                using var response = await client.SendAsync(request, limit.Token);
                // Hopscotch writes just after delivery. Hackrouter can take minutes; never poll it inline.
                if (hop && attempt == 0 && response.StatusCode == HttpStatusCode.NotFound)
                { await Task.Delay(100, limit.Token); continue; }
                if (!response.IsSuccessStatusCode) return default;
                var record = await NativeHttp.ReadAsync<JsonElement>(response, Json, limit.Token);
                return String(record, hop ? "request_id" : "id") == id ? NativeMediaOptions.SafeResult(record, ApiKey()) : default;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return default; }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or NotSupportedException) { return default; }
    }

    private JsonElement Enrich(JsonElement raw, Receipt receipt, string path)
    {
        raw = TrustedMetadata(raw);
        var usage = Property(raw, "usage");
        var evidence = receipt.Evidence;
        if (this is PowerspringProvider && String(usage, "cost") is { } euros) evidence["cost"] = euros;
        if (evidence.Count == 0 && receipt.Cost is null) return raw;
        var result = JsonObject.Create(raw)!;
        if ((result["metadata"] ??= new JsonObject()) is JsonObject metadata)
        {
            if (evidence.Count > 0) metadata.TryAdd(ProviderId, evidence);
            if (receipt.Cost is { } amount) metadata["gateway"] = Copy(ReportedProviderCost.Gateway(Property(Property(raw, "metadata"), "gateway"), amount));
        }
        // Native usage (especially Gemini modality detail) is authoritative. Never sum overlapping subsets.
        var counts = receipt.Counts;
        if (usage.ValueKind != JsonValueKind.Object && path != "messages" && counts.ValueKind == JsonValueKind.Object)
        {
            var input = Count(counts, "prompt_tokens");
            var output = Count(counts, "completion_tokens");
            var total = Count(counts, "total_tokens");
            var cached = Count(counts, "cache_read_input_tokens") ?? Count(counts, "cache_read_tokens");
            if (this is HackrouterProvider && Count(counts, "input_tokens") is { } uncached && Count(counts, "output_tokens") is { } generated)
            {
                long sum = (long)uncached + (cached ?? 0) + (Count(counts, "cache_write_5m_tokens") ?? 0) + (Count(counts, "cache_write_1h_tokens") ?? 0);
                if (sum + generated <= int.MaxValue) { input = (int)sum; output = generated; total = input + generated; }
            }
            if (input.HasValue && output.HasValue && total.HasValue)
            {
                var responses = path == "responses";
                var first = responses ? "input_tokens" : "prompt_tokens";
                var last = responses ? "output_tokens" : "completion_tokens";
                var fields = new JsonObject { [first] = input, [last] = output, ["total_tokens"] = total };
                if (cached.HasValue) fields[first + "_details"] = new JsonObject { ["cached_tokens"] = cached };
                if (Count(counts, "reasoning_tokens") is { } reasoning) fields[last + "_details"] = new JsonObject { ["reasoning_tokens"] = reasoning };
                result["usage"] = fields;
            }
        }
        return JsonSerializer.SerializeToElement(result, Json);
    }
}
