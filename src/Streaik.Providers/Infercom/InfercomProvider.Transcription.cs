using System.Globalization;
using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class InfercomProvider
{
    private static readonly HashSet<string> TranscriptionFields = new(StringComparer.OrdinalIgnoreCase) { "model", "file", "stream" };

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var form = new MultipartFormDataContent();
        var translate = model.EndsWith("/translate", StringComparison.OrdinalIgnoreCase);
        AddFile(form, "file", audio, mediaType, fileName);
        form.Add(new StringContent(translate ? model[..^"/translate".Length] : model), "model");
        var fields = NativeMediaOptions.Read(Id, options, TranscriptionFields);
        if (!string.IsNullOrWhiteSpace(language)) NativeMediaOptions.Set(fields, "language", language);
        foreach (var (name, value) in fields) Add(name, value);

        using var client = CreateClient();
        var key = ApiKey();
        using var upstream = await SendAsync(client, HttpMethod.Post, translate ? "audio/translations" : "audio/transcriptions",
            form, "Bearer", key, headers, ct);
        await upstream.Content.LoadIntoBufferAsync(4 * 1024 * 1024, ct);
        var text = await upstream.Content.ReadAsStringAsync(ct);
        var json = text.TrimStart().StartsWith('{') || text.TrimStart().StartsWith('[');
        var raw = NativeMediaOptions.SafeResult(json ? JsonSerializer.Deserialize<JsonElement>(text) : JsonSerializer.SerializeToElement(new { text }), key);
        var segments = Array(Property(raw, "segments")).Where(part => part.ValueKind == JsonValueKind.Object)
            .Select(part => new TranscriptionSegment { Text = String(part, "text") ?? "",
                StartSecond = Time(part, "start") ?? Time(part, "start_second") ?? Time(part, "startSecond") ?? 0,
                EndSecond = Time(part, "end") ?? Time(part, "end_second") ?? Time(part, "endSecond") ?? 0 }).ToArray();
        return new() { Text = String(raw, "text") ?? string.Join(" ", segments.Select(part => part.Text)), Language = String(raw, "language"),
            DurationInSeconds = Time(raw, "duration") ?? Time(Property(raw, "usage"), "seconds"), Segments = segments,
            ProviderMetadata = NativeMediaOptions.Metadata(Id, raw), Response = new() { ModelId = translate ? model : String(raw, "model") ?? model,
                Timestamp = DateTime.UtcNow, Body = json ? raw : Property(raw, "text"), Headers = NativeHttp.SafeResponseMetadataHeaders(upstream) } };

        void Add(string name, JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.Array)
                foreach (var item in value.EnumerateArray()) Add(name, item);
            else if (value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);
        }
    }

    private static double? Time(JsonElement body, string name) => Property(body, name) switch
    {
        { ValueKind: JsonValueKind.Number } value when value.TryGetDouble(out var number) && double.IsFinite(number) => number,
        { ValueKind: JsonValueKind.String } value when double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            && double.IsFinite(number) => number,
        _ => null
    };

    protected override JsonElement EmbeddingMetadataBody(JsonElement body) => NativeMediaOptions.SafeResult(body, ApiKey());
}
