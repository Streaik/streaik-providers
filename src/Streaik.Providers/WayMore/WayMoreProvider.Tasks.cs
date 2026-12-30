using System.Text.Json;
using Streaik.ChatCompletions.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class WayMoreProvider
{
    private async Task<ChatCompletion> RunTaskAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        NativeTextTask.Validate(request);
        var user = request.Messages.LastOrDefault(m => m.Role == "user") ?? throw new ProviderRequestException("A user message is required.");
        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, new HashSet<string>(), legacyMetadata: true);
        var key = ApiKey();
        using var client = CreateClient();
        if (request.Model == Ocr) return await ExtractAsync(client, key, user.Content, options, headers, ct);

        var question = NativeTextTask.Text(user.Content);
        if (string.IsNullOrWhiteSpace(question)) throw new ProviderRequestException("A research question is required.");
        var payload = options.Where(p => p.Key is "mode" or "max_turns" or "max_iterations" or "session_id").ToDictionary();
        NativeMediaOptions.Set(payload, "question", question);
        var (raw, _) = await NativeHttp.PostJsonAsync(client, "research", payload, Bearer(key), headers, Json, ct, errorCode: Code);
        var body = NativeMediaOptions.SafeResult(raw, key);
        var result = NativeTextTask.Result(Research, Id, String(body, "answer") ?? throw new JsonException("Missing research answer."), body);
        result.Id = String(body, "id") ?? result.Id;
        result.Created = ProviderModelJson.ReadCreated(body) ?? result.Created;
        return result;
    }

    private static async Task<ChatCompletion> ExtractAsync(HttpClient client, string key, ChatMessageContent content,
        Dictionary<string, JsonElement> options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (content.Parts?.OfType<ChatMessageFilePart>().ToArray() is not [var part]
            || content.Parts.Any(p => p is not (ChatMessageTextPart or ChatMessageFilePart)) || part.File.FileData is not { } data)
            throw new ProviderRequestException("PDF OCR requires one inline PDF.", 422);
        const string prefix = "data:application/pdf;base64,";
        if (data.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) data = data[prefix.Length..];
        if (data.Length > 14_000_000) throw new ProviderRequestException("PDF exceeds the upload limit.", 413);
        byte[] pdf;
        try { pdf = Convert.FromBase64String(data); }
        catch (FormatException) { throw new ProviderRequestException("Expected a base64 PDF."); }
        if (!pdf.AsSpan().StartsWith("%PDF"u8)) throw new ProviderRequestException("Invalid PDF signature.");
        var session = NativeMediaOptions.StringOption(options, "session_id");
        if (session?.Any(char.IsControl) == true) throw new ProviderRequestException("Invalid session ID.");
        using var form = new MultipartFormDataContent();
        AddFile(form, "file", new MemoryStream(pdf), "application/pdf", Path.GetFileName(part.File.Filename ?? "document.pdf"));
        form.Add(new StringContent("true"), "use_ocr");
        foreach (var (name, value) in options)
            if (name is "purpose" or "description" or "expires_in" or "session_id") form.Add(new StringContent(value.ToString()), name);
        using var upload = await SendAsync(client, HttpMethod.Post, "files", form, "Bearer", key, headers, ct, Code);
        var file = NativeMediaOptions.SafeResult(await NativeHttp.ReadAsync<JsonElement>(upload, Json, ct), key);
        if (String(file, "status") != "completed" || String(file, "id") is not { } id || !id.StartsWith("file_", StringComparison.Ordinal)
            || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')) throw new JsonException("WayMore PDF extraction did not complete.");
        var extracted = await NativeHttp.GetAsync<JsonElement>(client, $"files/{id}/content?format=text", h =>
        {
            h.Authorization = new("Bearer", key);
            if (!string.IsNullOrEmpty(session)) h.Add("X-Session-Id", session);
        }, ct);
        var body = NativeMediaOptions.SafeResult(extracted, key);
        if (String(body, "file_id") != id || String(body, "content") is not { } text) throw new JsonException("Missing or mismatched PDF content.");
        var result = NativeTextTask.Result(Ocr, Id, text, new { file, extraction = body });
        result.Created = ProviderModelJson.ReadCreated(file) ?? result.Created;
        return result;
    }
}
