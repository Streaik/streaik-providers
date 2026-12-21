using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class BytePlusRegistration
{
    public static IServiceCollection AddBytePlus(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, BytePlusProvider.Id, (sp, client) =>
        {
            var region = sp.RequestSetting(BytePlusProvider.Id, "Region")?.ToLowerInvariant();
            client.BaseAddress = new Uri(region switch
            {
                null or "ap-southeast" => "https://ark.ap-southeast.bytepluses.com/api/v3/",
                "eu-west" => "https://ark.eu-west.bytepluses.com/api/v3/",
                _ => throw new ProviderRequestException("BytePlus Region must be ap-southeast or eu-west.")
            });
        });
        PublicMediaDelivery.AddClient(services, BytePlusProvider.Delivery);
        return services.AddProvider<BytePlusProvider>(BytePlusProvider.Id);
    }
}

internal sealed partial class BytePlusProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, IResponsesProvider,
        IImageModelRoutingProvider, IStreamingImagesProvider, IVideoProvider
{
    internal const string Id = "byteplus";
    internal const string Delivery = "byteplus-delivery";
    private readonly BearerTextEndpoints _responses = new(clients, credentials, Id);

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _responses.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _responses.StreamResponseAsync(request, headers, ct);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { Length: > 0 } key || string.IsNullOrWhiteSpace(key)) yield break;
        var catalog = await FetchModelsAsync(key, ct);
        foreach (var item in Array(Property(catalog, "data")))
        {
            if (String(item, "id") is not { Length: > 0 } model || Property(item, "active").ValueKind == JsonValueKind.False) continue;
            var tasks = Strings(Property(item, "task_type"));
            var outputs = Strings(Property(Property(item, "modalities"), "output_modalities"));
            var type = Has("Image", "image") ? "image" : Has("Video", "video") ? "video"
                : Has("Embedding", null) ? "embedding" : Has("SpeechToText", null) ? "transcription"
                : Has("TextToSpeech", "audio") ? "speech" : IsImageModel(model) ? "image" : IsVideoModel(model) ? "video" : "language";
            var limits = Property(item, "token_limits");
            yield return new() { Id = model, Name = String(item, "name") ?? model, OwnedBy = String(item, "owned_by") ?? "BytePlus",
                Type = type, Description = String(item, "description"), Created = ProviderModelJson.ReadCreated(item),
                ContextWindow = Int(limits, "context_window"), MaxTokens = Int(limits, "max_output_token_length") };

            bool Has(string task, string? modality) => outputs.Contains(modality, StringComparer.OrdinalIgnoreCase)
                || tasks.Any(value => value.Contains(task, StringComparison.OrdinalIgnoreCase));
        }
    }

    private static int? Int(JsonElement body, string name)
        => Property(body, name) is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out var value) ? value : null;

    private static string[] Strings(JsonElement value) => value.ValueKind == JsonValueKind.String ? [value.GetString()!]
        : Array(value).Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!).ToArray();

    public Task<bool> IsImageModelAsync(string model, CancellationToken ct) => Task.FromResult(IsImageModel(model));
    private static bool IsImageModel(string model) => model.Contains("seedream", StringComparison.OrdinalIgnoreCase)
        || model.Contains("seededit", StringComparison.OrdinalIgnoreCase);
    internal static bool IsVideoModel(string model) => model.Contains("seedance", StringComparison.OrdinalIgnoreCase);
}
