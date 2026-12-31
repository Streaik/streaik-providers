using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Streaik.ChatCompletions.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class CloudRakerProvider
{
    private static Dictionary<string, JsonElement> Options(Dictionary<string, JsonElement> options, params string[] extra)
        => options.Where(p => p.Key is "metadata" or "notify" or "deadline" || extra.Contains(p.Key))
            .ToDictionary(p => p.Key, p => p.Value);

    private async Task<ArraySegment<byte>> DownloadAsync(string url, string mime, CancellationToken ct)
    {
        using var delivery = clients.CreateClient(Delivery);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        return (await PublicMediaDelivery.DownloadBytesAsync(delivery, url, mime, FileLimit, timeout.Token)).Data;
    }

    private async Task<JsonElement> JsonOutputAsync(JsonElement output, CancellationToken ct)
    {
        var data = Property(output, "json");
        if (data.ValueKind is JsonValueKind.Object or JsonValueKind.Array) return data;
        if (String(output, "jsonUrl") is not { } url) throw new JsonException("Missing CloudRaker JSON result.");
        var bytes = await DownloadAsync(url, "application/json", ct);
        data = JsonSerializer.Deserialize<JsonElement>(bytes.AsSpan());
        return data.ValueKind is JsonValueKind.Object or JsonValueKind.Array ? data : throw new JsonException("Invalid CloudRaker JSON result.");
    }

    // Keep metering and job identifiers, not expiring bearer links, in replayable metadata.
    private static Dictionary<string, JsonElement> Details(Completed result)
        => result.Job.EnumerateObject().Where(p => p.Name is "id" or "usage" or "status" or "capability" or "created_at" or "completed_at")
            .ToDictionary(p => p.Name, p => p.Value);

    public async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Model != "parse") throw new ProviderRequestException("Use CloudRaker parse for document chat.");
        NativeTextTask.Validate(request);
        var options = NativeDocumentChat.Options(request, Id, ["file", "files"], "metadata");
        var parts = (NativeDocumentChat.LatestUser(request).Parts ?? []).Where(p => p is ChatMessageFilePart or ChatMessageImagePart).ToArray();
        if (parts.Length != 1) throw new ProviderRequestException("CloudRaker parse requires one document.", 422);
        Input input;
        if (parts[0] is ChatMessageFilePart { File.FileId: { Length: > 0 } id }) input = new(FileId: id);
        else
        {
            var file = NativeDocumentChat.ReadFile(parts[0], 0, allowUrl: true);
            input = new(file.Filename, file.MediaType, file.Base64, Url: file.Url,
                Processing: options.TryGetValue("processing", out var mode) ? mode.ToString() : null);
        }
        var result = await RunAsync("parse", [input], Options(options), headers, ct);
        var markdown = String(result.Output, "markdown");
        if (markdown == null && String(result.Output, "markdownUrl") is { } url)
            markdown = Encoding.UTF8.GetString((await DownloadAsync(url, "text/markdown", ct)).AsSpan());
        if (markdown == null) throw new JsonException("Missing CloudRaker Markdown result.");
        var json = await JsonOutputAsync(result.Output, ct);
        var details = Details(result);
        details["files"] = JsonSerializer.SerializeToElement(new[] { new { filename = input.Name, mediaType = input.Mime, response = json } }, Json);
        return NativeTextTask.Result(request.Model, Id, markdown, details);
    }

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        yield return NativeTextTask.Completed(await CompleteChatAsync(request, headers, ct));
    }

    internal Task<TranscriptionResponse> TranscribeUrlAsync(string url, string? name, IReadOnlyDictionary<string, JsonElement>? options,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = NativeMediaOptions.Read(Id, options, new HashSet<string>(), legacyMetadata: true);
        if (fields.ContainsKey("file")) throw new ProviderRequestException("Send a single audio source.");
        var processing = fields.TryGetValue("processing", out var mode) ? mode.ToString() : null;
        return TranscriptAsync(new(name, Url: url, Processing: processing), fields, headers, ct);
    }

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Unknown CloudRaker transcription model.");
        var fields = NativeMediaOptions.Read(Id, options, new HashSet<string>(), legacyMetadata: true);
        var source = fields.GetValueOrDefault("file");
        var input = new Input(fileName, mediaType, Audio: audio);
        if (source.ValueKind != JsonValueKind.Undefined)
        {
            if (!audio.CanSeek || audio.Length != 0) throw new ProviderRequestException("Send a single audio source.");
            if (source.ValueKind != JsonValueKind.Object || source.TryGetProperty("url", out _) == source.TryGetProperty("id", out _))
                throw new ProviderRequestException("Provide a CloudRaker file ID or HTTPS URL.");
            input = String(source, "url") is { } url ? new(String(source, "name"), Url: url, Processing: String(source, "processing"))
                : new(FileId: String(source, "id"), Processing: String(source, "processing"));
        }
        return TranscriptAsync(input, fields, headers, ct);
    }

    private async Task<TranscriptionResponse> TranscriptAsync(Input input, Dictionary<string, JsonElement> fields,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var result = await RunAsync("transcribe", [input], Options(fields), headers, ct);
        var transcript = await JsonOutputAsync(result.Output, ct);
        var segments = Property(transcript, "segments");
        if (segments.ValueKind != JsonValueKind.Array) throw new JsonException("Missing CloudRaker transcript segments.");
        var timed = HttpFileTranscription.Timings(transcript, "segments", "text").ToArray();
        if (timed.Length != segments.GetArrayLength()) throw new JsonException("Invalid CloudRaker segment.");
        var words = segments.EnumerateArray().SelectMany(segment => HttpFileTranscription.Timings(segment, "words", "word")).ToArray();
        var details = Details(result);
        details["json"] = transcript;
        return new()
        {
            Text = string.Join(' ', timed.Select(s => s.Text.Trim())), Language = String(transcript, "language"),
            Segments = timed, Words = words, Usage = TranscriptionJson.Usage(result.Job),
            ProviderMetadata = NativeMediaOptions.Metadata(Id, details),
            Response = new() { ModelId = "transcribe", Timestamp = DateTime.UtcNow, Body = transcript }
        };
    }
}
