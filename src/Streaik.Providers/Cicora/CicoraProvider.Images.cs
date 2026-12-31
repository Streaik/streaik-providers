using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

internal sealed partial class CicoraProvider
{
    public Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImagesAsync(request, null, headers, ct);
    public Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => ImagesAsync(request, request, headers, ct);

    private static Dictionary<string, JsonElement> ImageFields<T>(T request, bool stream)
    {
        var fields = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        fields.Remove("images");
        fields.Remove("mask");
        if (stream) Set(fields, "stream", true);
        else { fields.Remove("stream"); fields.Remove("partial_images"); }
        return fields;
    }

    private async Task<OpenAIImagesResponse> ImagesAsync<T>(T request, OpenAIImageEditRequest? edit, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = ImageFields(request, false);
        if (edit != null && edit.Images is not { Length: > 0 } && edit.ImageFiles is not { Length: > 0 } && !fields.ContainsKey("inputImageIds") && !fields.ContainsKey("job_id"))
            throw new ProviderRequestException("Cicora editing requires a reference image or saved asset.");
        if (fields.ContainsKey("inputImageIds")) Set(fields, "operation", "edit");
        using var client = CreateClient();
        JsonElement raw;
        var durable = fields.Remove("async", out var job) && job.ValueKind == JsonValueKind.True || fields.ContainsKey("job_id") || fields.ContainsKey("inputImageIds");
        var tariff = durable ? null : await FlatImageTariffAsync(fields, edit != null, ct);
        if (durable)
            raw = await ImageJobAsync(client, fields, edit, headers, ct);
        else if (edit == null)
            raw = await NativeHttp.PostAsync<object, JsonElement>(client, "images/generations", fields, Bearer(ApiKey()), headers, Json, ct);
        else
        {
            using var form = new MultipartFormDataContent();
            AddFields(form, ToObject(fields));
            foreach (var file in edit.ImageFiles ?? []) AddFile(form, "image[]", file);
            foreach (var image in edit.Images ?? []) AddDataImage(form, "image[]", image.ImageUrl);
            if (edit.MaskFile != null) AddFile(form, "mask", edit.MaskFile);
            else if (edit.Mask != null) AddDataImage(form, "mask", edit.Mask.ImageUrl);
            raw = await JsonAsync<JsonElement>(client, HttpMethod.Post, "images/edits", form, "Bearer", ApiKey(), headers, ct);
        }
        raw = SafeResult(raw, ApiKey());
        var result = CompatibleImageGeneration.ReadResult(raw, Id, StringOption(fields, "output_format") ?? "png", true);
        var bill = Property(raw, "billing");
        var cost = String(bill, "settlement_status") == "settled" && String(bill, "refund_coverage") != "unknown"
            ? ReportedProviderCost.Amount(Property(bill, "net_amount")) : null;
        var metadata = result.AdditionalProperties!["providerMetadata"].Deserialize<Dictionary<string, JsonElement>>()!;
        if (bill.ValueKind == JsonValueKind.Undefined && tariff is { } rate && result.Data is { Count: > 0 } delivered)
        {
            cost = rate.Price * delivered.Count;
            var native = ToObject(metadata[Id]);
            native["pricing"] = ToObject(new { currency = rate.Currency, pricePerImage = rate.Price, count = delivered.Count });
            metadata[Id] = JsonSerializer.SerializeToElement(native);
        }
        if (cost != null)
            result.AdditionalProperties["providerMetadata"] = JsonSerializer.SerializeToElement(ReportedProviderCost.Attach(metadata, cost));
        if (StringOption(fields, "response_format") != "url")
        {
            using var delivery = CreateClient("cicora-delivery");
            await CompatibleImageGeneration.InlineImagesAsync(delivery, result, ct);
        }
        return result;
    }

    private async Task<(decimal Price, string Currency)?> FlatImageTariffAsync(Dictionary<string, JsonElement> fields, bool edit, CancellationToken ct)
    {
        JsonElement[] rows;
        try { rows = await Rows("images/models", ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or OperationCanceledException or UpstreamHttpException)
        { return null; } // Optional pricing metadata must not prevent generation.
        var matches = rows.Where(r => String(r, "id") == StringOption(fields, "model") && Property(r, "available").ValueKind == JsonValueKind.True).ToArray();
        if (matches is not [var row]) return null;
        var caps = Property(row, "capabilities");
        var prices = Array(Property(row, "pricing")).Where(p => Property(p, "enabled").ValueKind == JsonValueKind.True
            && String(p, "operation") == (edit ? "EDIT" : "GENERATION")).ToArray();
        foreach (var (field, fallback) in new[] { ("resolution", "defaultResolution"), ("size", "defaultSize"), ("quality", "defaultQuality") })
        {
            var selection = StringOption(fields, field) ?? String(caps, fallback);
            if (selection == "auto" || field == "size" && selection != null && !fields.ContainsKey(field) && fields.ContainsKey("aspect_ratio")) return null;
            prices = prices.Where(p => String(p, field) == selection).ToArray();
        }
        if (prices is not [var price] || Property(price, "dimensionRule").ValueKind != JsonValueKind.Null
            || String(price, "currency") is not { Length: > 0 } currency || ReportedProviderCost.Amount(Property(price, "pricePerImage")) is not { } amount) return null;
        return (amount, currency);
    }

    private async Task<JsonElement> ImageJobAsync(HttpClient client, Dictionary<string, JsonElement> fields,
        OpenAIImageEditRequest? edit, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        const string path = "images/jobs";
        if (edit != null && !fields.ContainsKey("job_id"))
        {
            Set(fields, "operation", "edit");
            var ids = Array(fields.GetValueOrDefault("inputImageIds")).Select(v => v.GetString()).ToList();
            foreach (var file in edit.ImageFiles ?? []) ids.Add(await Upload(form => AddFile(form, "file", file)));
            foreach (var image in edit.Images ?? []) ids.Add(await Upload(form => AddDataImage(form, "file", image.ImageUrl)));
            Set(fields, "inputImageIds", ids);
            if (edit.MaskFile != null) Set(fields, "maskImageId", await Upload(form => AddFile(form, "file", edit.MaskFile), true));
            else if (edit.Mask != null) Set(fields, "maskImageId", await Upload(form => AddDataImage(form, "file", edit.Mask.ImageUrl), true));
        }
        var job = await PollAsync(client, path, fields, headers, ct);
        var result = ToObject(job);
        foreach (var item in result["data"]?.AsArray() ?? [])
        {
            var index = item?["index"]?.GetValue<int>() ?? throw new JsonException("Missing image index.");
            var (data, mime) = await DownloadOutputAsync(client, $"{path}/{JobId(job)}", index, "image", ct);
            item!["b64_json"] = data;
            item["media_type"] = mime;
        }
        return JsonSerializer.SerializeToElement(result, Json);

        async Task<string> Upload(Action<MultipartFormDataContent> add, bool mask = false)
        {
            using var form = new MultipartFormDataContent();
            add(form);
            if (mask) form.Add(new StringContent("mask"), "role");
            var asset = await JsonAsync<JsonElement>(client, HttpMethod.Post, "images/input-assets", form, "Bearer", ApiKey(), new Dictionary<string, string>(), ct);
            return String(asset, "id") ?? throw new JsonException("Missing Cicora image asset ID.");
        }
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageGenerationRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var fields = ImageFields(request, true);
        if (fields.ContainsKey("async") || fields.ContainsKey("job_id")) throw new ProviderRequestException("Image jobs do not support streaming.");
        using var client = CreateClient();
        var completed = false;
        await foreach (var item in NativeHttp.StreamAsync<object, JsonElement>(client, "images", fields, Bearer(ApiKey()), headers, Json, _ => false, ct))
        {
            var type = String(item, "type");
            if (type == "image_generation.completed") completed = true;
            yield return SafeResult(item, ApiKey());
            if (type == "error") yield break;
        }
        if (!completed) throw new IOException("Cicora did not return a final image.");
    }

    public async IAsyncEnumerable<JsonElement> StreamImagesAsync(OpenAIImageEditRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var result = await EditImageAsync(request, headers, ct);
        using var delivery = CreateClient("cicora-delivery");
        await CompatibleImageGeneration.InlineImagesAsync(delivery, result, ct);
        foreach (var image in result.Data ?? []) yield return CompletedImage(result, true, image.B64Json!);
    }
}
