using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class SambaNovaProvider
{
    private const int MaxAgentFileBytes = 20 * 1024 * 1024;
    private static readonly Dictionary<string, string> AgentNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["mainagent"] = "Main Agent", ["coding"] = "Coding Agent", ["datascience"] = "Data Science Agent",
        ["deepresearch"] = "Deep Research Agent", ["financialanalysis"] = "Financial Analysis Agent"
    };
    private static readonly HashSet<string> AgentControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "stream", "store", "background", "input", "messages", "tools", "file", "files", "files_count" };

    private static bool IsAgentModel([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? model)
        => model?.StartsWith("agent/", StringComparison.OrdinalIgnoreCase) == true;

    private async Task<ResponseResult> RunAgentAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsAgentModel(request.Model) || !AgentNames.ContainsKey(request.Model["agent/".Length..]))
            throw new ProviderRequestException("Unknown SambaNova agent model.", 422);
        var agent = request.Model["agent/".Length..].ToLowerInvariant();
        if (request.Tools?.Count > 0) throw new ProviderRequestException("SambaNova agents use their own tools.", 422);
        var fields = NativeMediaOptions.Read(Id, request.AdditionalProperties, AgentControls);
        if (fields.Remove("threadId", out var thread)) fields.TryAdd("thread_id", thread);
        if (fields.Remove("fileIdsJson", out var fileIds)) fields.TryAdd("file_ids_json", fileIds);
        var interactive = fields.Keys.Any(name => name.Equals("resume", StringComparison.OrdinalIgnoreCase)
            || name.Equals("thread_id", StringComparison.OrdinalIgnoreCase) || name.Equals("file_ids_json", StringComparison.OrdinalIgnoreCase));

        var messages = request.Input?.Items?.OfType<ResponseInputMessage>().ToArray() ?? [];
        var turns = messages.Select(message => (message.Role, Text: MessageText(message))).Where(turn => !string.IsNullOrWhiteSpace(turn.Text)).ToArray();
        var prompt = new[] { request.Input?.Text, turns.LastOrDefault(turn => turn.Role == ResponseRole.User).Text,
            turns.LastOrDefault().Text, request.Instructions,
            fields.GetValueOrDefault("prompt") is { ValueKind: JsonValueKind.String } option ? option.GetString() : null }
            .FirstOrDefault(text => !string.IsNullOrWhiteSpace(text));
        if (prompt is null) throw new ProviderRequestException("SambaNova agent requests require a prompt.");
        NativeMediaOptions.Set(fields, "prompt", prompt);
        var files = messages.SelectMany(message => message.Content.Parts ?? []).OfType<InputFilePart>().ToArray();
        if (agent == "coding" && !fields.ContainsKey("code"))
        {
            var code = string.Join('\n', ReadFiles(files).Select(file => Encoding.UTF8.GetString(file.Bytes)));
            if (string.IsNullOrWhiteSpace(code)) throw new ProviderRequestException("SambaNova's coding agent requires code or an inline code file.");
            NativeMediaOptions.Set(fields, "code", code);
        }

        using var client = CreateClient(AgentsClient);
        using var content = agent == "datascience" ? AgentForm(fields, files) : (HttpContent)JsonContent.Create(fields, options: Json);
        var path = agent + (interactive ? "/interactive" : "");
        var raw = await JsonAsync<JsonElement>(client, HttpMethod.Post, path, content, "Bearer", ApiKey(), headers, ct);
        if (raw.ValueKind != JsonValueKind.Object) throw new JsonException("Invalid SambaNova agent response.");
        var text = new[] { String(raw, "result"), String(raw, "html"), String(raw, "content"), String(raw, "text"),
            String(Property(raw, "interrupt"), "message"), String(raw, "title") }.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        var status = String(raw, "status")?.Trim().ToLowerInvariant() switch
        {
            "failed" or "error" => "failed", "interrupt" or "requires_action" => "incomplete", _ => "completed"
        };
        var id = $"resp_{Guid.NewGuid():N}";
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var metadata = new Dictionary<string, JsonElement> { [Id] = raw };
        return new ResponseResult
        {
            Id = id, Model = request.Model, CreatedAt = now, CompletedAt = status == "completed" ? now : null, Status = status,
            Error = status == "failed" ? new() { Message = "SambaNova reported an agent failure." } : null,
            Output = text is null ? [] : [new ResponseInputMessage { Id = id + "_message", Role = ResponseRole.Assistant,
                Status = "completed", Content = new ResponseContentPart[] { new OutputTextPart(text) }, AdditionalProperties = metadata }],
            AdditionalProperties = metadata
        };
    }

    private async IAsyncEnumerable<ResponseStreamPart> StreamAgentAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        // The agent endpoint is batch-only; frame its response using the existing Responses protocol.
        var result = await RunAgentAsync(request, headers, ct);
        yield return new ResponseCreated { Response = new() { Id = result.Id, Model = result.Model, CreatedAt = result.CreatedAt, Status = "in_progress" } };
        var seq = 1;
        if (result.Output.FirstOrDefault() is ResponseInputMessage item && result.Status != "failed")
        {
            var id = item.Id!;
            var text = ((OutputTextPart)item.Content.Parts![0]).Text;
            yield return new ResponseOutputItemAdded { SequenceNumber = seq++, Item = new()
                { Id = id, Type = "message", Role = "assistant", Status = "in_progress", Content = JsonSerializer.SerializeToElement(System.Array.Empty<object>()) } };
            yield return new ResponseContentPartAdded { SequenceNumber = seq++, ItemId = id, Part = new() { Type = "output_text", Text = "", Annotations = [] } };
            yield return new ResponseOutputTextDelta { SequenceNumber = seq++, ItemId = id, Delta = text };
            yield return new ResponseOutputTextDone { SequenceNumber = seq++, ItemId = id, Text = text };
            yield return new ResponseContentPartDone { SequenceNumber = seq++, ItemId = id, Part = new() { Type = "output_text", Text = text, Annotations = [] } };
            yield return new ResponseOutputItemDone { SequenceNumber = seq++, Item = new() { Id = id, Type = "message", Role = "assistant",
                Status = "completed", Content = JsonSerializer.SerializeToElement(item.Content, ResponseJson.Default) } };
        }
        yield return result.Status switch
        {
            "failed" => new ResponseFailed { Response = result, SequenceNumber = seq },
            "incomplete" => new ResponseIncompleteEvent { Response = result, SequenceNumber = seq },
            _ => new ResponseCompleted { Response = result, SequenceNumber = seq }
        };
    }

    private static string MessageText(ResponseInputMessage message) => message.Content.Text
        ?? string.Join('\n', (message.Content.Parts ?? []).Select(part => part switch
        {
            InputTextPart input => input.Text, OutputTextPart output => output.Text, _ => null
        }).Where(text => !string.IsNullOrWhiteSpace(text)));

    private static MultipartFormDataContent AgentForm(Dictionary<string, JsonElement> fields, IEnumerable<InputFilePart> files)
    {
        var form = new MultipartFormDataContent();
        try
        {
            AddFields(form, ToObject(fields));
            foreach (var file in ReadFiles(files))
                AddFile(form, "files", new MemoryStream(file.Bytes, writable: false), file.Mime, file.Name);
            return form;
        }
        catch { form.Dispose(); throw; }
    }

    private static IEnumerable<(byte[] Bytes, string Mime, string Name)> ReadFiles(IEnumerable<InputFilePart> files)
    {
        var count = 0;
        var totalBytes = 0;
        foreach (var file in files)
        {
            var (bytes, mime) = ReadFile(file);
            if ((totalBytes += bytes.Length) > MaxAgentFileBytes) throw new ProviderRequestException("SambaNova agent files exceed the inline size limit.", 413);
            count++;
            yield return (bytes, mime, file.Filename ?? $"file-{count}");
        }
    }

    private static (byte[] Bytes, string Mime) ReadFile(InputFilePart file)
    {
        if (string.IsNullOrWhiteSpace(file.FileData)) throw new ProviderRequestException("SambaNova requires inline file data; file IDs and remote URLs are not supported.", 422);
        var data = file.FileData;
        var mime = "application/octet-stream";
        if (data.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = data.IndexOf(',');
            if (comma is < 12 or > 128 || !data[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
                throw new ProviderRequestException("Invalid SambaNova inline file data.");
            mime = data[5..(comma - 7)];
            data = data[(comma + 1)..];
        }
        if (data.Length > ((MaxAgentFileBytes + 2) / 3) * 4) throw new ProviderRequestException("SambaNova agent file exceeds the inline size limit.", 413);
        try
        {
            var bytes = Convert.FromBase64String(data);
            if (bytes.Length is 0 or > MaxAgentFileBytes) throw new ProviderRequestException("Invalid SambaNova inline file size.", 413);
            return (bytes, mime);
        }
        catch (FormatException) { throw new ProviderRequestException("Invalid SambaNova base64 file."); }
    }
}
