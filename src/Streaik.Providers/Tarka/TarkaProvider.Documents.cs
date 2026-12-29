using System.Runtime.CompilerServices;
using System.Text.Json;
using Streaik.ChatCompletions.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed partial class TarkaProvider
{
    private static Dictionary<string, JsonElement>? DocumentFields(ChatCompletionOptions request)
    {
        if (!IsDocument(request.Model)) return null;
        var fields = NativeDocumentChat.Options(request, Id, ["model", "image", "images", "stream"]);
        // Keep ordinary image messages on Chat Completions. File parts and page-level options need the dedicated endpoint.
        return request.Model == Layout || fields.Keys.Any(k => k is "output_format" or "include" or "layout_shape" or "prompt")
            || NativeDocumentChat.LatestUser(request).Parts?.OfType<ChatMessageFilePart>().Any() == true ? fields : null;
    }

    public override Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => DocumentFields(request) is { } fields ? DocumentAsync(request, fields, headers, ct) : base.CompleteChatAsync(request, headers, ct);

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (DocumentFields(request) is { } fields)
        {
            yield return NativeTextTask.Completed(await DocumentAsync(request, fields, headers, ct));
            yield break;
        }
        // Only Chat Completions has a documented OCR chunk schema.
        await foreach (var update in base.StreamChatAsync(request, headers, ct)) yield return update;
    }

    private async Task<ChatCompletion> DocumentAsync(ChatCompletionOptions request, Dictionary<string, JsonElement> fields,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        NativeTextTask.Validate(request);
        var layout = request.Model == Layout;
        var images = NativeDocumentChat.Read(request, allowUrl: false);
        if (layout && images.Length != 1) throw new ProviderRequestException("Tarka layout requires one image.", 422);
        NativeMediaOptions.Set(fields, "model", request.Model);
        if (images.Length == 1) NativeMediaOptions.Set(fields, "image", images[0].Base64);
        else NativeMediaOptions.Set(fields, "images", images.Select(x => x.Base64));
        if (!layout)
        {
            var prompt = string.Join("\n", NativeDocumentChat.LatestUser(request).Parts!.OfType<ChatMessageTextPart>().Select(p => p.Text));
            if (prompt.Length > 0) fields.TryAdd("prompt", JsonSerializer.SerializeToElement(prompt));
            var chat = ChatPayload(request, false);
            foreach (var name in new[] { "max_tokens", "temperature" })
                if (chat.TryGetValue(name, out var value)) fields.TryAdd(name, value);
            if (chat.TryGetValue("max_completion_tokens", out var max)) fields.TryAdd("max_tokens", max);
        }
        await RequireAliasAsync(request.Model, "language", ct);
        using var client = CreateClient();
        var raw = await NativeHttp.PostAsync<object, JsonElement>(client, layout ? "document/layout" : "ocr", fields, ChatAuth(), headers, Json, ct);
        var safe = NativeMediaOptions.SafeResult(raw, ApiKey());
        if (layout && Property(safe, "regions").ValueKind != JsonValueKind.Array) throw new JsonException("Missing Tarka layout regions.");
        var output = layout ? safe.GetProperty("regions").GetRawText() : String(safe, "text") ?? throw new JsonException("Missing OCR text.");
        var result = NativeTextTask.Result(request.Model, Id, output, safe);
        if (NativeUsage(safe) is { } usage) result.Usage = usage.Deserialize<ChatCompletionUsage>(Json);
        return result;
    }
}
