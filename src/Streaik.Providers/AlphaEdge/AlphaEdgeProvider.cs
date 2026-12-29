using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class AlphaEdgeProviderRegistration
{
    public static IServiceCollection AddAlphaEdge(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, AlphaEdgeProvider.Id, (_, client) =>
        {
            client.BaseAddress = new Uri("https://api-endpoints.alphaedge-ai.com/models/");
            client.Timeout = TimeSpan.FromMinutes(5);
        });
        return services.AddProvider<AlphaEdgeProvider>(AlphaEdgeProvider.Id);
    }
}

internal sealed class AlphaEdgeProvider(IHttpClientFactory clients, IProviderCredentials credentials) : IModelListingProvider,
    IChatCompletionsProvider, INativeChatOptionsProvider, IChatAudioRoutingProvider, ITranscriptionProvider
{
    internal const string Id = "alphaedge";
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase) { "model", "audio", "file" };
    internal Action<object>? NativeUsageObserver { get; set; }
    public bool UsesScopedChatOptions => true;
    public bool IsSpeechModel(string model) => false;
    public bool IsTranscriptionModel(string model) => model == "alphaaudio-v1";

    // The catalog uses compact IDs. Only these three OCR paths are documented (not Medium).
    internal static string? OcrSlug(string model) => model switch
    {
        "alphadigit-max" => "alpha-digit-max",
        "alphadigit-fast" => "alpha-digit-fast",
        "alphadigit-handwritten" => "alpha-digit-handwritten",
        _ => null
    };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var model in StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct))
            if (OcrSlug(model.Id) is not null || IsTranscriptionModel(model.Id)) yield return model;
    }

    public async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        NativeTextTask.Validate(request);
        var slug = OcrSlug(request.Model) ?? throw new ProviderRequestException("Unknown AlphaEdge OCR model.", 422);
        var files = NativeDocumentChat.Read(request, allowUrl: false);
        var options = NativeDocumentChat.Options(request, Id, ["image", "file"]);
        var fields = new JsonObject { ["pdf_password"] = NativeMediaOptions.StringOption(options, "pdf_password") };
        AddBoolean(fields, options, "enable_bbox");
        using var client = clients.CreateClient(Id);
        var result = await NativeDocumentChat.PostFilesAsync(client, Id, request.Model, $"{slug}/ocr", "X-API-Key", RequiredKey(credentials, Id),
            headers, files, "image", fields, "text", ct);
        // A PDF's page_size is not a page count. Handwriting is billed by zone, never by page or word.
        var usage = new Dictionary<string, int> { ["input_documents"] = files.Length };
        if (slug != "alpha-digit-handwritten" && files.All(f => f.MediaType is "image/jpeg" or "image/png" or "image/webp" or "image/bmp" or "image/gif"))
            usage["pages"] = files.Length;
        NativeUsageObserver?.Invoke(usage);
        return result;
    }

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        yield return NativeTextTask.Completed(await CompleteChatAsync(request, headers, ct));
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Unknown AlphaEdge transcription model.", 422);
        var native = NativeMediaOptions.Read(Id, options, Controls);
        var fields = new JsonObject();
        AddBoolean(fields, native, "enable_diarization");
        AddBoolean(fields, native, "enable_postcorrect");
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var form = new MultipartFormDataContent();
        AddFile(form, "audio", audio, mediaType, fileName);
        AddFields(form, fields);
        using var request = new HttpRequestMessage(HttpMethod.Post, "alpha-audio-v1/transcript") { Content = form };
        request.Headers.Add("X-API-Key", key);
        NativeHttp.ApplyHeaders(request, headers);
        using var upstream = await NativeHttp.SendAsync(client, request, ct);
        var result = await HttpFileTranscription.ReadTextAsync(upstream, Id, model, key, "audio_duration_seconds", ct);
        if (result.Usage is { } usage) NativeUsageObserver?.Invoke(usage);
        return result;
    }

    private static void AddBoolean(JsonObject fields, Dictionary<string, JsonElement> options, string name)
    {
        if (!options.TryGetValue(name, out var value)) return;
        fields[name] = bool.TryParse(value.ToString(), out var flag) ? flag : throw new ProviderRequestException($"{name} must be a boolean.", 422);
    }
}
