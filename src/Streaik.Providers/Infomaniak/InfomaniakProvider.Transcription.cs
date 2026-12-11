using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.Infomaniak;

internal sealed partial class InfomaniakProvider
{
    private const int AudioLimit = 32 * 1024 * 1024;
    private static readonly HashSet<string> TranscriptionControls = new(StringComparer.OrdinalIgnoreCase)
        { "file", "audio", "model", "stream", "batch_id", "product_id" };

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = ApiKey();
        var fields = Read(Id, options, TranscriptionControls);
        var file = await BoundedBase64Async(audio, AudioLimit, ct);
        Set(fields, "file", file);
        Set(fields, "model", model);
        if (!string.IsNullOrWhiteSpace(language)) Set(fields, "language", language);
        using var client = CreateClient();
        var product = await ProductAsync(client, key, ct);
        var created = await NativeHttp.PostAsync<Dictionary<string, JsonElement>, JsonElement>(client, $"1/ai/{product}/openai/audio/transcriptions",
            fields, Bearer(key), headers, Json, ct);
        var id = String(created, "batch_id");
        if (id is not { Length: > 0 and <= 256 } || id is "." or ".." || id.Any(char.IsControl))
            throw new JsonException("Infomaniak returned an invalid transcription batch ID.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        var token = timeout.Token;
        var delay = TimeSpan.FromSeconds(1);
        try
        {
            while (true)
            {
                using var response = await SendAsync(client, HttpMethod.Get, $"1/ai/{product}/results/{Uri.EscapeDataString(id)}", null, "Bearer", key, headers, token);
                var batch = await NativeHttp.ReadAsync<JsonElement>(response, Json, token);
                switch (String(batch, "status")?.ToLowerInvariant())
                {
                    case "success":
                        return Transcript(batch, created, key, file, model, NativeHttp.SafeResponseMetadataHeaders(response));
                    case "failed":
                    case "cancelled":
                    case "canceled":
                        throw new ProviderRequestException("The Infomaniak transcription batch did not complete successfully.", 502);
                    case null:
                    case "":
                        throw new JsonException("Infomaniak returned no transcription batch status.");
                }
                await Task.Delay(delay, token);
                delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 1.5, 5));
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            throw new ProviderRequestException("The Infomaniak transcription batch timed out.", 504);
        }
    }

    private static TranscriptionResponse Transcript(JsonElement batch, JsonElement created, string key, string file, string model,
        Dictionary<string, string> headers)
    {
        var data = Property(batch, "data");
        var rawText = data.ValueKind == JsonValueKind.String ? data.GetString() : null;
        if (rawText?.TrimStart().StartsWith('{') == true)
        {
            try { data = JsonSerializer.Deserialize<JsonElement>(rawText, Json); }
            catch (JsonException) { /* Some transcript text starts with a literal brace. */ }
        }
        if (data.ValueKind is not (JsonValueKind.String or JsonValueKind.Object))
            throw new JsonException("Infomaniak returned no transcription data.");
        var segments = Array(Property(data, "segments")).Select(segment => new TranscriptionSegment
        {
            Text = String(segment, "text") ?? "", StartSecond = Number(segment, "start") ?? 0, EndSecond = Number(segment, "end") ?? 0
        }).ToArray();
        var text = data.ValueKind == JsonValueKind.String ? rawText! : String(data, "text")
            ?? (Property(data, "segments").ValueKind == JsonValueKind.Array ? string.Join(' ', segments.Select(segment => segment.Text))
                : throw new JsonException("Infomaniak returned no transcript text."));
        var raw = SafeMediaResult(batch, key, [file]);
        return new() { Text = text, Segments = segments, Language = String(data, "language"),
            DurationInSeconds = Number(data, "duration") ?? Number(data, "duration_in_seconds"),
            ProviderMetadata = Metadata(Id, new { submission = SafeMediaResult(created, key, [file]), result = raw }),
            Response = new() { ModelId = model, Body = raw, Headers = headers, Timestamp = DateTime.UtcNow } };
    }

    private static double? Number(JsonElement data, string name)
        => Property(data, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out var number) ? number : null;
}
