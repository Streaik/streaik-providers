using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Interfaze;

public static class InterfazeRegistration
{
    public static IServiceCollection AddInterfaze(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, InterfazeProvider.Id, "https://api.interfaze.ai/v1/");
        return services.AddProvider<InterfazeProvider>(InterfazeProvider.Id);
    }
}

internal sealed partial class InterfazeProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "interfaze";
    private const int AudioLimit = 25 * 1024 * 1024;
    protected override bool AcceptChatOptionEnvelopes => true;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { Length: > 0 } key || string.IsNullOrWhiteSpace(key)) yield break;
        var response = await FetchModelsAsync(key, ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in Array(Property(response, "data")))
        {
            if (String(item, "id") is not { } model || string.IsNullOrWhiteSpace(model) || !seen.Add(model)) continue;
            var price = Property(item, "pricing");
            var rates = ProviderPrices.ReadPair(price, "prompt", "completion");
            if (rates is not null && ProviderPrices.TokenPrice(Property(price, "input_cache_read")) is >= 0 and var cached)
                rates.InputCacheRead = cached;
            yield return new() { Id = model, Name = String(item, "name") ?? model, Type = String(item, "type") ?? "language",
                Description = String(item, "description"), OwnedBy = String(item, "owned_by") ?? Id, Pricing = rates,
                ContextWindow = Int(Property(item, "context_length")), MaxTokens = Int(Property(item, "max_output_length")) };
        }
    }

    private static int? Int(JsonElement value) => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;

    public override IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => base.StreamChatAsync(request, new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase) { ["x-show-additional-info"] = "true" }, ct);

    protected override void PrepareCompatibleRequest(ChatCompletionOptions request)
    {
        base.PrepareCompatibleRequest(request);
        foreach (var message in request.Messages)
        {
            if (message.Content.Parts is not { } parts) continue;
            JsonArray? native = null;
            for (var index = 0; index < parts.Count; index++)
            {
                var part = JsonSerializer.SerializeToElement(parts[index], Json);
                if (String(part, "type") != "input_audio") continue;
                var audio = Property(part, "input_audio");
                var format = String(audio, "format") ?? throw new ProviderRequestException("Interfaze audio requires a format.");
                var data = String(audio, "data") ?? throw new ProviderRequestException("Interfaze audio requires data.");
                native ??= JsonSerializer.SerializeToNode(message.Content, Json)!.AsArray();
                native[index] = AudioFile(data, AudioMime(format), $"audio.{format}");
            }
            if (native is not null) message.Content = JsonSerializer.SerializeToElement(native, Json);
        }
    }

    private static string AudioMime(string format)
    {
        var value = format.ToLowerInvariant();
        if (value.StartsWith("audio/", StringComparison.Ordinal)) value = value[6..];
        if (value.Length is < 1 or > 32 || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '+' or '.')))
            throw new ProviderRequestException("Invalid Interfaze audio format.");
        return value switch { "mp3" or "mpeg" => "audio/mpeg", "wav" or "wave" => "audio/wav", "m4a" or "mp4" => "audio/mp4", _ => "audio/" + value };
    }

    private static JsonObject AudioFile(string data, string mediaType, string fileName)
    {
        if (!Uri.TryCreate(data, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https") || url.UserInfo.Length != 0)
        {
            if (data.Length > AudioLimit * 4L / 3 + 256) throw new ProviderRequestException("Interfaze audio is too large.", 413);
            var attachment = data.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? EmbeddedAttachment.FromDataUrl(data, fileName)
                : EmbeddedAttachment.FromBase64(data, mediaType, fileName);
            if (!attachment.MediaType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
                throw new ProviderRequestException("Interfaze requires audio input.", 415);
            if (!data.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) data = $"data:{mediaType};base64,{data}";
        }
        return new() { ["type"] = "file", ["file"] = new JsonObject { ["filename"] = fileName, ["file_data"] = data } };
    }
}
