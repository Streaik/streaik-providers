using System.Text;
using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class TrueOpenProvider : IImageModelRoutingProvider, IStreamingSpeechProvider
{
    private static readonly HashSet<string> SpeechOptions = ["voice", "response_format", "speed", "instructions"];

    public async Task<bool> IsImageModelAsync(string model, CancellationToken ct) => await ResolveTypeAsync(model, ct) == "image";

    public async Task<OpenAIImagesResponse> GenerateImageAsync(OpenAIImageGenerationRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var entry = await FindAsync(request.Model, "image", ct);
        var body = ImageFields(request);
        using var payload = JsonContent.Create(body, options: Json);
        return await ImageAsync(entry, "images/generations", payload, headers, ct);
    }

    public async Task<OpenAIImagesResponse> EditImageAsync(OpenAIImageEditRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var entry = await FindAsync(request.Model, "image", ct);
        if (Property(entry, "edits").ValueKind != JsonValueKind.True)
            throw new ProviderRequestException("This TrueOpen model does not advertise image edits.", 422);
        if ((request.Images?.Length ?? 0) + (request.ImageFiles?.Length ?? 0) != 1 || request.MaskFile != null && request.Mask != null)
            throw new ProviderRequestException("Supply one image and at most one mask.", 422);
        var fields = ImageFields(request);
        fields.Remove("images");
        fields.Remove("image");
        fields.Remove("mask");
        using var form = new MultipartFormDataContent();
        AddFields(form, ToObject(fields));
        if (request.ImageFiles is [var file]) AddFile(form, "image", file);
        else AddDataImage(form, "image", request.Images![0].ImageUrl);
        if (request.MaskFile is { } mask) AddFile(form, "mask", mask);
        if (request.Mask is { } reference) AddDataImage(form, "mask", reference.ImageUrl);
        return await ImageAsync(entry, "images/edits", form, headers, ct);
    }

    private static Dictionary<string, JsonElement> ImageFields<T>(T request)
    {
        var fields = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true);
        fields.Remove("stream");
        fields.Remove("partial_images");
        NativeMediaOptions.Set(fields, "response_format", "b64_json");
        return fields;
    }

    private async Task<OpenAIImagesResponse> ImageAsync(JsonElement entry, string path, HttpContent content,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = CreateClient();
        using var response = await SendAsync(client, HttpMethod.Post, path, content, "Bearer", ApiKey(), headers, ct);
        var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var result = CompatibleImageGeneration.ReadInlineResult(body, Id, "png");
        var count = result.Data!.Count;
        var cost = Cost(entry, "image", count);
        var metadata = result.AdditionalProperties!["providerMetadata"].Deserialize<Dictionary<string, JsonElement>>()!;
        result.AdditionalProperties["providerMetadata"] = JsonSerializer.SerializeToElement(ReportedProviderCost.Attach(metadata, cost), Json);
        return ImageProviderUsage.Capture(result, metadata[Id], NativeHttp.SafeResponseMetadataHeaders(response),
            JsonSerializer.SerializeToElement(new { generated_images = count }, Json));
    }

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(request.Input)) throw new ProviderRequestException("Speech input is required.");
        var bytes = Encoding.UTF8.GetByteCount(request.Input);
        if (bytes > 600 || request.Input.EnumerateRunes().Count() > 200)
            throw new ProviderRequestException("TrueOpen speech accepts up to 200 characters and 600 UTF-8 bytes.", 422);
        var entry = await FindAsync(request.Model, "speech", ct);
        var body = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true, legacyMetadata: true, scopedOverrides: SpeechOptions);
        body.Remove("stream");
        body.Remove("stream_format");
        NativeVideoMedia.Default(body, "voice", "alloy");
        var format = SpeechWire.Format(NativeMediaOptions.StringOption(body, "response_format"));
        NativeMediaOptions.Set(body, "response_format", format);
        var metadata = NativeMediaOptions.Metadata(Id, new { usage = new { input_bytes = bytes } });
        return await SpeechWire.SendAsync(CreateClient(), Id, body, ChatAuth(), headers, format, false, ct,
            responseMetadata: _ => ReportedProviderCost.Attach(metadata, Cost(entry, "byte", bytes))!);
    }
}
