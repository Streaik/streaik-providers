using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.Lara;

public static class LaraRegistration
{
    public static IServiceCollection AddLara(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, LaraProvider.Id, "https://api.laratranslate.com/");
        return services.AddProvider<LaraProvider>(LaraProvider.Id);
    }
}

internal sealed partial class LaraProvider(IHttpClientFactory clients, IProviderCredentials credentials, TimeProvider? timeProvider = null)
    : IModelListingProvider, IChatCompletionsProvider, INativeChatOptionsProvider, IImageProvider, IStreamingImagesProvider
{
    internal const string Id = "lara";
    private const string Prefix = "translate/";
    private const string AuthPath = "/v2/auth";
    private static readonly HashSet<string> TextControls = new(StringComparer.OrdinalIgnoreCase)
        { "target", "q", "input", "text", "model", "messages", "stream", "stream_options", "tools", "tool_choice", "response_format", "token" };
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    public bool UsesScopedChatOptions => true;

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id))) yield break;
        var access = Access();
        using var client = clients.CreateClient(Id);
        var token = await AuthenticateAsync(client, access, ct);
        var languages = await NativeHttp.GetAsync<JsonElement>(client, "v2/languages", NativeHttp.Bearer(token), ct);
        if (languages.ValueKind != JsonValueKind.Array) throw new JsonException("Lara returned an invalid language list.");
        foreach (var locale in languages.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString()!.Trim()).Where(IsLocale).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var name = DisplayName(locale);
            yield return new() { Id = Prefix + locale, Name = $"Translate to {name}", Type = "language", OwnedBy = "Lara", Description = locale, Tags = ["translate"] };
            yield return new() { Id = Prefix + locale, Name = $"Translate image to {name}", Type = "image", OwnedBy = "Lara", Description = locale, Tags = ["translate"] };
        }
    }

    public async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        NativeTextTask.Validate(request);
        if (request.Functions?.Any() == true || request.FunctionCall is not null || request.NumberOfChoices is > 1
            || request.ToolChoiceOption is not (null or ChatCompletionToolChoiceMode { Mode: "none" }))
            throw new ProviderRequestException("Lara translation does not accept tools or multiple choices.", 422);
        var target = Target(request.Model);
        var parts = NativeDocumentChat.LatestUser(request);
        var text = parts.Text ?? string.Join('\n', (parts.Parts ?? []).Select(part => part is ChatMessageTextPart item
            ? item.Text : throw new ProviderRequestException("Lara text translation requires text input.", 422)).Where(item => !string.IsNullOrWhiteSpace(item)));
        if (string.IsNullOrWhiteSpace(text)) throw new ProviderRequestException("Lara requires text in the latest user message.");
        var payload = Read(Id, request.AdditionalProperties, TextControls, legacyMetadata: true);
        Alias(payload, "sourceHint", "source_hint");
        Alias(payload, "adaptTo", "adapt_to");
        Alias(payload, "contentType", "content_type");
        Alias(payload, "timeoutInMillis", "timeout");
        Alias(payload, "noTrace", "no_trace");
        Set(payload, "target", target);
        Set(payload, "q", text);

        var access = Access();
        using var client = clients.CreateClient(Id);
        var token = await AuthenticateAsync(client, access, ct);
        using var message = NativeHttp.Post("v2/translate", payload, NativeHttp.Bearer(token), headers, Json, "application/json");
        ApplyNoTrace(message, payload.GetValueOrDefault("no_trace"));
        using var response = await NativeHttp.SendAsync(client, message, ct);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var content = await BoundedBytesAsync(stream, 4 * 1024 * 1024, ct);
        var result = Safe(LastTranslation(content), access, token);
        return NativeTextTask.Result(request.Model, Id, String(result, "translation") ?? throw new JsonException("Lara returned no translation."), result);
    }

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        yield return NativeTextTask.Completed(await CompleteChatAsync(request, headers, ct));
    }

    private static JsonElement LastTranslation(ArraySegment<byte> content)
    {
        // The native response can be a single result or newline-delimited reasoning snapshots.
        try { return JsonSerializer.Deserialize<JsonElement>(content.AsSpan(), Json); }
        catch (JsonException)
        {
            using var reader = new StringReader(Encoding.UTF8.GetString(content.AsSpan()));
            var terminal = default(JsonElement);
            while (reader.ReadLine() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                terminal = JsonSerializer.Deserialize<JsonElement>(line, Json);
            }
            return terminal;
        }
    }

    private (string Id, string Secret) Access()
    {
        var key = RequiredKey(credentials, Id);
        var separator = key.IndexOf(':');
        if (separator <= 0 || string.IsNullOrWhiteSpace(key[..separator]) || string.IsNullOrWhiteSpace(key[(separator + 1)..]))
            throw new ProviderRequestException("Lara credentials must use ID:Secret.");
        return (key[..separator].Trim(), key[(separator + 1)..].Trim());
    }

    private async Task<string> AuthenticateAsync(HttpClient client, (string Id, string Secret) access, CancellationToken ct)
    {
        // Lara v2 signs the token exchange only. The uppercase MD5 is the native Content-MD5 field;
        // HMAC-SHA256 authenticates the request. Match the signing format used by the official Lara SDK.
        const string mediaType = "application/json";
        var body = JsonSerializer.Serialize(new { id = access.Id }, Json);
        var checksum = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(body)));
        var date = clock.GetUtcNow().ToString("R", CultureInfo.InvariantCulture);
        var challenge = $"POST\n{AuthPath}\n{checksum}\n{mediaType}\n{date}";
        var signature = Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(access.Secret), Encoding.UTF8.GetBytes(challenge)));
        using var request = new HttpRequestMessage(HttpMethod.Post, AuthPath) { Content = new StringContent(body, Encoding.UTF8, mediaType) };
        request.Headers.TryAddWithoutValidation("Date", date);
        request.Content.Headers.TryAddWithoutValidation("Content-MD5", checksum);
        request.Headers.TryAddWithoutValidation("Authorization", "Lara:" + signature);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) throw new UpstreamHttpException(response.StatusCode, "Lara rejected the credential exchange.");
        var result = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        return String(result, "token") is { Length: > 0 } token ? token : throw new JsonException("Lara did not issue an access token.");
    }

    private static JsonElement Safe(JsonElement value, (string Id, string Secret) access, string token)
        => SafeResult(SafeResult(SafeResult(value, token), access.Secret), access.Id + ":" + access.Secret);

    private static void Alias(Dictionary<string, JsonElement> payload, string oldName, string nativeName)
    {
        if (payload.Remove(oldName, out var value)) payload.TryAdd(nativeName, value);
    }

    private static void ApplyNoTrace(HttpRequestMessage message, JsonElement setting)
    {
        if (setting.ValueKind == JsonValueKind.True || setting.ValueKind == JsonValueKind.String && setting.GetString() == "true")
        {
            message.Headers.Remove("X-No-Trace");
            message.Headers.Add("X-No-Trace", "true");
        }
    }

    private static bool IsLocale(string locale) => locale is { Length: > 0 and <= 48 }
        && char.IsAsciiLetter(locale[0]) && locale.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    private static string Target(string model) => model.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) && IsLocale(model[Prefix.Length..])
        ? model[Prefix.Length..] : throw new ProviderRequestException("Lara expects a translate/<target-language> model.", 422);

    private static string DisplayName(string locale)
    {
        try { return CultureInfo.GetCultureInfo(locale.Replace('_', '-')).EnglishName; }
        catch (CultureNotFoundException) { return locale; }
    }
}
