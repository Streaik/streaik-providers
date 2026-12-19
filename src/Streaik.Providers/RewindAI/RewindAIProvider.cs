using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.RewindAI;

public static class RewindAIProviderRegistration
{
    public static IServiceCollection AddRewindAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, RewindAIProvider.Id, "https://api.rewind.ai/v1/");
        PublicMediaDelivery.AddClient(services, RewindAIProvider.Assets);
        return services.AddProvider<RewindAIProvider>(RewindAIProvider.Id);
    }
}

internal sealed partial class RewindAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IStreamingImagesProvider, IImageProvider,
        IStreamingSpeechProvider, ITranscriptionProvider, IStreamingTranscriptionProvider, IVideoProvider
{
    internal const string Id = "rewindai";
    internal const string Assets = Id + "-assets";
    protected override bool AcceptChatOptionEnvelopes => true;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        using var client = CreateClient();
        // The native catalog is public; do not attach the inference key to its request.
        var root = await NativeHttp.GetAsync<JsonElement>(client, "models", _ => { }, ct);
        foreach (var item in Array(Property(root, "models")))
        {
            if (String(item, "id") is not { Length: > 0 } id || Property(item, "active").ValueKind == JsonValueKind.False) continue;
            var type = Text(item, "type", "modality")?.ToLowerInvariant() switch
            {
                "text-to-image" or "image_generation" => "image",
                "text-to-video" or "video_generation" => "video",
                var native => native
            };
            yield return new() { Id = id, Name = String(item, "name") ?? id, Type = type ?? "model",
                OwnedBy = String(item, "owned_by") ?? "RewindAI", Description = String(item, "description"),
                Created = ProviderModelJson.ReadCreated(item) };
        }
    }

    private static string? Text(JsonElement node, params string[] names)
        => names.Select(name => String(node, name)).FirstOrDefault(value => !string.IsNullOrEmpty(value));

    private static Dictionary<string, JsonElement> Options(IReadOnlyDictionary<string, JsonElement>? options, IReadOnlySet<string> controls)
        => NativeMediaOptions.Read(Id, options, controls, legacyMetadata: true);

    private static void SetIfPresent<T>(Dictionary<string, JsonElement> body, string name, T? value)
    {
        if (value is not null) NativeMediaOptions.Set(body, name, value);
    }

    private static bool IsWebUrl(string value)
        => Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http";

    private static string? InlineData(string value, string family, ref string mime)
    {
        if (!value.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return value;
        var comma = value.IndexOf(',');
        if (comma < 0 || !value.AsSpan(5, comma - 5).EndsWith(";base64", StringComparison.OrdinalIgnoreCase)) return null;
        var type = value[5..(comma - 7)];
        if (!type.StartsWith(family + "/", StringComparison.OrdinalIgnoreCase) || type.Contains(';')) return null;
        mime = type;
        return value[(comma + 1)..];
    }
}
