using System.Text.Json;
using Streaik.Responses;

namespace Streaik.Providers;

internal static class WebTaskInput
{
    internal static void RejectTools(ResponseRequest request, string provider)
    {
        var choice = request.ToolChoice is JsonElement { ValueKind: JsonValueKind.String } raw ? raw.GetString() : request.ToolChoice as string;
        if (request.Tools?.Any() == true || request.ToolChoice is not null && choice is not ("auto" or "none"))
            throw new ProviderRequestException($"{provider} uses its native web capabilities and does not accept client tools.", 422);
    }

    internal static string Text(ResponseInputMessage? message, string separator = "\n") => message?.Content.Text
        ?? string.Join(separator, (message?.Content.Parts ?? []).Select(part => part switch
        {
            InputTextPart input => input.Text, OutputTextPart output => output.Text, _ => null
        }).Where(text => !string.IsNullOrWhiteSpace(text)));

    internal static IEnumerable<string> FileUrls(ResponseInputMessage? message) => (message?.Content.Parts ?? [])
        .Select(part => part switch { InputFilePart file => file.FileUrl ?? file.FileData, InputImagePart image => image.ImageUrl, _ => null })
        .Select(value => HttpUrl(value, httpsOnly: true)).OfType<string>();

    internal static string? HttpUrl(string? value, bool httpsOnly = false)
        => Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == "https" || !httpsOnly && uri.Scheme == "http")
            && uri.UserInfo.Length == 0 ? uri.AbsoluteUri : null;

    internal static object Citation(string url, string title, int start, int end)
        => new { type = "url_citation", url, title, start_index = start, end_index = end };
}
