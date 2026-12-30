using System.Text.Json;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class SoniloProvider
{
    public bool IsSpeechModel(string model) => model == Music;
    public bool IsTranscriptionModel(string model) => false;

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = MediaJobs.Options(Id, request.AdditionalProperties, "duration", "segments", "mode", "output_format", "variants_num", "stems", "callback_url");
        if (request.Model != Music || string.IsNullOrWhiteSpace(request.Input) || request.Input.Length > 2000
            || request.ResponseFormat is not (null or "m4a") || NativeMediaOptions.StringOption(fields, "mode") is not (null or "stream")
            || fields.Keys.Any(k => k is "output_format" or "variants_num" or "stems" or "callback_url"))
            throw new ProviderRequestException("Sonilo text-to-music requires a prompt of up to 2000 characters and streaming M4A output.", 422);
        if (fields.TryGetValue("duration", out var duration) && (duration.ValueKind != JsonValueKind.Number
            || !duration.TryGetInt32(out var seconds) || seconds is < 5 or > 360))
            throw new ProviderRequestException("Sonilo duration must be 5–360 seconds.", 422);
        fields["prompt"] = JsonSerializer.SerializeToElement(request.Input);
        fields["mode"] = JsonSerializer.SerializeToElement("stream");
        using var form = new MultipartFormDataContent();
        AddFields(form, ToObject(fields));
        using var client = CreateClient();
        using var response = await SendAsync(client, HttpMethod.Post, Music, form, "Bearer", ApiKey(), headers, ct,
            raw => (String(raw, "code") ?? ErrorCode(raw)) is "payment_required" ? "insufficient_balance" : String(raw, "code") ?? ErrorCode(raw));
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        var tracks = new SortedDictionary<int, MemoryStream>();
        int? expected = null;
        var total = 0;
        string? title = null;
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var frame = JsonSerializer.Deserialize<JsonElement>(line);
            ValidateEnvelope(frame);
            switch (String(frame, "type"))
            {
                case "title": title = String(NativeMediaOptions.SafeResult(frame, ApiKey()), "title"); break;
                case "audio_chunk":
                    var index = frame.GetProperty("stream_index").GetInt32();
                    var count = frame.GetProperty("num_streams").GetInt32();
                    expected ??= count;
                    if (index < 0 || index >= count || count != expected) throw new JsonException("Invalid Sonilo stream index.");
                    var bytes = frame.GetProperty("data").GetBytesFromBase64();
                    if (bytes.Length > AssetLimit - total) throw new IOException("Sonilo audio exceeds the inline limit.");
                    total += bytes.Length;
                    if (!tracks.TryGetValue(index, out var buffer)) tracks.Add(index, buffer = new());
                    buffer.Write(bytes);
                    break;
                case "complete":
                    if (tracks.Count != expected || tracks.Values.Any(t => t.Length == 0)) throw new JsonException("Missing Sonilo audio.");
                    // The speech body carries stream zero; preserve any other streams as independent audio items.
                    var extra = tracks.Skip(1).Select(track => new { stream_index = track.Key, type = "audio", mimeType = "audio/mp4",
                        data = Convert.ToBase64String(track.Value.GetBuffer(), 0, (int)track.Value.Length) });
                    var metadata = JsonSerializer.SerializeToElement(new { title, num_streams = expected, audio = extra }, Json);
                    return MediaJobs.Speech(Id, new(tracks[0].GetBuffer(), 0, (int)tracks[0].Length), "audio/mp4", metadata, null);
            }
        }
        throw new IOException("Sonilo music stream ended before completion.");
    }
}
