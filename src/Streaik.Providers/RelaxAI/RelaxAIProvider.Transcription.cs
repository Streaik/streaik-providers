using System.Text.Json;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.RelaxAI;

internal sealed partial class RelaxAIProvider
{
    private static readonly HashSet<string> TranscriptionControls = new(StringComparer.OrdinalIgnoreCase) { "model", "file", "stream" };
    private static readonly HashSet<string> RepeatedFields = new(StringComparer.OrdinalIgnoreCase)
        { "timestamp_granularities", "known_speaker_names", "known_speaker_references" };

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = NativeMediaOptions.Read(Id, options, TranscriptionControls, legacyMetadata: true)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(language)) fields["language"] = JsonSerializer.SerializeToElement(language);
        fields.TryAdd("response_format", JsonSerializer.SerializeToElement("verbose_json"));

        using var form = new MultipartFormDataContent();
        AddFile(form, "file", audio, mediaType, fileName);
        form.Add(new StringContent(model), "model");
        foreach (var (name, value) in fields)
        {
            if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) continue;
            var field = name.EndsWith("[]", StringComparison.Ordinal) ? name[..^2] : name;
            if (RepeatedFields.Contains(field) && value.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in value.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String) throw new ProviderRequestException($"RelaxAI {field} requires string values.");
                    form.Add(new StringContent(item.GetString()!), field.ToLowerInvariant());
                }
            }
            else form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);
        }

        using var client = CreateClient();
        var key = ApiKey();
        using var message = new HttpRequestMessage(HttpMethod.Post, "audio/transactions") { Content = form };
        NativeHttp.ApplyHeaders(message, headers);
        Bearer(key)(message.Headers);
        using var response = await NativeHttp.SendAsync(client, message, ct);
        var responseHeaders = NativeHttp.SafeResponseMetadataHeaders(response);
        if (response.Content.Headers.ContentType?.MediaType == "text/plain")
        {
            var text = await response.Content.ReadAsStringAsync(ct);
            return new() { Text = text, Response = new() { Timestamp = DateTime.UtcNow, ModelId = model, Headers = responseHeaders } };
        }

        using var raw = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        var body = raw.RootElement;
        if (body.ValueKind != JsonValueKind.Object || Property(body, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            throw new JsonException("Invalid RelaxAI transcription response.");
        var segments = Array(Property(body, "segments")).Select(segment =>
        {
            var start = Number(segment, "start", "start_second", "startSecond") ?? 0;
            return new TranscriptionSegment { Text = String(segment, "text") ?? "", StartSecond = start,
                EndSecond = Math.Max(start, Number(segment, "end", "end_second", "endSecond") ?? start) };
        }).ToArray();
        return new()
        {
            Text = String(body, "text") ?? string.Join(' ', segments.Select(segment => segment.Text)),
            DurationInSeconds = Number(body, "duration") ?? Number(Property(body, "usage"), "seconds"),
            Language = String(body, "language"), Segments = segments,
            ProviderMetadata = HttpFileTranscription.Metadata(Id, NativeMediaOptions.SafeResult(body, key), responseHeaders),
            Response = new() { Timestamp = DateTime.UtcNow, ModelId = model, Headers = responseHeaders }
        };
    }

    private static double? Number(JsonElement body, params string[] aliases)
    {
        foreach (var name in aliases)
            if (Property(body, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out var number) && double.IsFinite(number))
                return number;
        return null;
    }
}
