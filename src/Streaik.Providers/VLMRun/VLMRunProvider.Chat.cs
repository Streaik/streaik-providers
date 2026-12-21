using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Streaik.ChatCompletions.Models;
using Streaik.Responses;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.VLMRun;

internal sealed partial class VLMRunProvider
{
    private const string Downloads = "downloads";

    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var result = await base.CompleteChatAsync(request, headers, ct);
        if (IsOrion(request.Model))
        {
            var session = ReadSession(result.AdditionalProperties);
            var output = string.Join('\n', result.Choices.Select(choice => choice.Message?.Content));
            var files = await OrionArtifactsAsync(session, output, ct);
            if (files.Length != 0) AttachDownloads(result.AdditionalProperties ??= [], files);
        }
        return result;
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var orion = IsOrion(request.Model);
        StringBuilder text = new();
        string? session = null, id = null;
        await foreach (var part in base.StreamChatAsync(request, headers, ct))
        {
            if (orion)
            {
                session = ReadSession(part.AdditionalProperties) ?? session;
                id = part.Id ?? id;
                foreach (var choice in part.Choices ?? [])
                    if (choice.Delta?.Content is { } content && text.Length < 4 * 1024 * 1024)
                        text.Append(content.AsSpan(0, Math.Min(content.Length, 4 * 1024 * 1024 - text.Length)));
            }
            yield return part;
        }
        if (!orion || session is null) yield break;
        var files = await OrionArtifactsAsync(session, text.ToString(), ct);
        if (files.Length == 0) yield break;
        var terminal = new ChatCompletionUpdate { Id = id ?? $"chatcmpl_{Guid.NewGuid():N}", Object = "chat.completion.chunk", Model = request.Model, AdditionalProperties = [] };
        AttachDownloads(terminal.AdditionalProperties, files);
        yield return terminal;
    }

    private async Task<ResponseMcpCallItem[]> OrionArtifactsAsync(string? session, string? output, CancellationToken ct)
    {
        if (session is not { Length: > 0 and <= 200 }) return [];
        var references = ArtifactIds(output);
        if (references.Count == 0) return [];
        using var client = CreateClient();
        List<ResponseMcpCallItem> files = [];
        await foreach (var file in ArtifactsAsync(client, ApiKey(), "session_id", session, ct, references, onlyReferenced: true)) files.Add(file);
        return [.. files];
    }

    private static string? ReadSession(Dictionary<string, JsonElement>? props)
        => props?.GetValueOrDefault("session_id") is { ValueKind: JsonValueKind.String } session ? session.GetString() : null;

    private static void AttachDownloads(Dictionary<string, JsonElement> extensions, ResponseMcpCallItem[] files)
    {
        var metadata = extensions.GetValueOrDefault("providerMetadata") is { ValueKind: JsonValueKind.Object } meta
            ? meta.EnumerateObject().ToDictionary(p => p.Name, p => p.Value) : new Dictionary<string, JsonElement>();
        var scoped = metadata.GetValueOrDefault(Id) is { ValueKind: JsonValueKind.Object } own
            ? own.EnumerateObject().ToDictionary(p => p.Name, p => p.Value) : new Dictionary<string, JsonElement>();
        scoped[Downloads] = JsonSerializer.SerializeToElement<ResponseInputItem[]>(files, ResponseJson.Default);
        metadata[Id] = JsonSerializer.SerializeToElement(scoped, Json);
        extensions["providerMetadata"] = JsonSerializer.SerializeToElement(metadata, Json);
    }

    internal static IEnumerable<ResponseMcpCallItem> ChatDownloads(Dictionary<string, JsonElement>? extensions)
    {
        var scoped = Property(extensions?.GetValueOrDefault("providerMetadata") ?? default, Id);
        foreach (var raw in Array(Property(scoped, Downloads)).Take(FileLimit))
            if (raw.Deserialize<ResponseInputItem>(ResponseJson.Default) is ResponseMcpCallItem
                { ServerLabel: Id, Name: "download_file", Output: not null } file && IsDownload(file.Id))
                yield return file;
    }

    internal static bool IsDownload(string? id) => id?.StartsWith("vlmrun-file-", StringComparison.Ordinal) == true;
}
