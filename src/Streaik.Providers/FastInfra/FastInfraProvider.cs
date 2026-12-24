using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class FastInfraRegistration
{
    public static IServiceCollection AddFastInfra(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, FastInfraProvider.Id, (_, client) =>
        {
            client.BaseAddress = new Uri("https://api.fastinfra.ai/v1/");
            client.Timeout = TimeSpan.FromMinutes(10);
        });
        ProviderServiceCollectionExtensions.AddClient(services, FastInfraProvider.PricesClient, (_, client) =>
        {
            client.BaseAddress = new Uri("https://www.fastinfra.ai/");
            client.Timeout = TimeSpan.FromSeconds(5);
        });
        services.AddMemoryCache();
        return services.AddProvider<FastInfraProvider>(FastInfraProvider.Id);
    }
}

internal sealed partial class FastInfraProvider(IHttpClientFactory clients, IProviderCredentials credentials, IMemoryCache cache)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IStreamingSpeechProvider, ITranscriptionProvider,
        INativeAudioTranscriptionProvider, IChatAudioRoutingProvider, IVideoProvider
{
    internal const string Id = "fastinfra", PricesClient = Id + "-prices";
    internal const string Whisper = "openai/whisper-large-v3-turbo", Kokoro = "hexgrad/kokoro-82m", Chatterbox = "resembleai/chatterbox-multilingual";
    private const int MaxAudioBytes = 25 * 1024 * 1024;
    private static readonly string[] EmbeddingModels = ["nomic-embed-text", "mxbai-embed-large", "all-minilm"];
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "voice", "speed", "response_format", "stream", "stream_format", "instructions" };
    private static readonly string[] SpeechHeaders = ["X-Speech-Stream", "X-Speech-Truncated", "X-Queue-Position", "X-Queue-Wait-Seconds", "X-Speech-Worker"];

    private CompatibleTranscriptionEndpoints Transcriptions { get; } = new(clients, credentials, Id, path: "audio/transcriptions",
        includeResponseMetadata: true, acceptPlainText: true, sanitizeResponseMetadata: true);

    protected override void PrepareCompatibleRequest(ChatCompletionOptions request) { } // Keep native OpenAI-compatible fields intact.

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        var videos = await VideoModelsAsync(ct);
        var prices = await PricesAsync(ct);
        var seen = new HashSet<(string, string)>();
        foreach (var video in videos.Values)
        {
            var model = new Model { Id = video.Id, Name = video.Name, Type = "video", Tags = ["video"], OwnedBy = video.OwnedBy };
            FillModel(model, prices);
            if (seen.Add((model.Id, "video"))) yield return model;
        }
        foreach (var (id, name, type) in new[]
        {
            (Whisper, "Whisper Large V3 Turbo", "transcription"), (Kokoro, "Kokoro 82M", "speech"),
            (Chatterbox, "Chatterbox Multilingual", "speech")
        }.Concat(EmbeddingModels.Select(id => (id, id, "embedding"))))
        {
            seen.Add((id, type));
            yield return new() { Id = id, Name = name, Type = type, OwnedBy = "FastInfra" };
        }
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (IsSpeechModel(model.Id) || IsTranscriptionModel(model.Id) || EmbeddingModels.Contains(model.Id, StringComparer.Ordinal) || IsEmbeddingAlias(model.Id)) continue;
            var category = String(prices.GetValueOrDefault(model.Id), "category");
            var type = category switch
            {
                "chat" or "vision" => "language",
                "embeddings" => "embedding",
                null when videos.ContainsKey(model.Id) || IsLtx(model.Id) => null,
                null when model.Type is null or "model" or "language" or "chat" or "vision" => "language",
                null when model.Type is "embedding" or "embeddings" => "embedding",
                _ => null
            };
            if (type is null || !seen.Add((model.Id, type))) continue;
            model.Type = type;
            FillModel(model, prices);
            yield return model;
        }
    }

    internal async Task<string?> ResolveModelTypeAsync(string model, CancellationToken ct)
    {
        if (IsSpeechModel(model)) return "speech";
        if (IsTranscriptionModel(model)) return "transcription";
        if (EmbeddingModels.Contains(model, StringComparer.Ordinal) || IsEmbeddingAlias(model)) return "embedding";
        if (IsLtx(model) || (await VideoModelsAsync(ct)).ContainsKey(model)) return "video";
        return null;
    }

    private async Task<Dictionary<string, Model>> VideoModelsAsync(CancellationToken ct)
    {
        var key = ApiKey();
        var partition = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        return (await cache.GetOrCreateAsync((Id, "videos", partition), async entry =>
        {
            try
            {
                using var client = CreateClient();
                using var lookup = CancellationTokenSource.CreateLinkedTokenSource(ct);
                lookup.CancelAfter(TimeSpan.FromSeconds(5));
                var response = await NativeHttp.GetAsync<JsonElement>(client, "videos/models", Bearer(key), lookup.Token);
                var result = new Dictionary<string, Model>(StringComparer.Ordinal);
                foreach (var row in Array(Property(response, "data")))
                    if (String(row, "id") is { Length: > 0 } id)
                        result.TryAdd(id, new() { Id = id, Name = String(row, "name") ?? id, Type = "video", Tags = ["video"],
                            OwnedBy = String(row, "owned_by") ?? "FastInfra" });
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5);
                return result;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or OperationCanceledException)
            {
                // Video availability must not take down chat on deployments without the video API.
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(30);
                return [];
            }
        }))!;
    }

    private async Task<Dictionary<string, JsonElement>> PricesAsync(CancellationToken ct)
        => (await cache.GetOrCreateAsync((Id, "public-prices"), async entry =>
        {
            var prices = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            try
            {
                using var client = CreateClient(PricesClient);
                var response = await NativeHttp.GetAsync<JsonElement>(client, "pricing.json", static _ => { }, ct);
                if (String(response, "unit") == "usd_per_million_tokens")
                    foreach (var row in Array(Property(response, "models")))
                    {
                        if (String(row, "id") is { Length: > 0 } id) prices[id] = row;
                        foreach (var alias in Array(Property(row, "aliases")))
                            if (alias.ValueKind == JsonValueKind.String && alias.GetString() is { Length: > 0 } name) prices.TryAdd(name, row);
                    }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or OperationCanceledException) { }
            entry.AbsoluteExpirationRelativeToNow = prices.Count == 0 ? TimeSpan.FromSeconds(30) : TimeSpan.FromMinutes(5);
            return prices;
        }))!;

    private void FillModel(Model model, Dictionary<string, JsonElement> prices)
    {
        var item = prices.GetValueOrDefault(model.Id);
        if (ProviderPrices.ReadPair(item, "input", "output") is { } rate)
        {
            rate.Input /= 1_000_000m;
            rate.Output /= 1_000_000m;
            model.Pricing = rate;
        }
        model.ContextWindow ??= ReadContextWindow(item);
        if (model.MaxTokens is null && Property(item, "max_output_tokens") is { ValueKind: JsonValueKind.Number } max && max.TryGetInt32(out var tokens))
            model.MaxTokens = tokens;
    }

    private static bool IsEmbeddingAlias(string model) => model is "text-embedding-3-small" or "text-embedding-ada-002" or "text-embedding-3-large"
        or "nomic-ai/nomic-embed-text-v1.5" or "mixedbread-ai/mxbai-embed-large-v1" or "sentence-transformers/all-MiniLM-L6-v2";

    internal static string SpeechModel(string model) => model switch
    {
        "kokoro" or "kokoro-82m" or "tts-1" => Kokoro,
        "chatterbox" or "chatterbox-multilingual" or "tts-1-hd" => Chatterbox,
        _ => model
    };

    public bool IsSpeechModel(string model) => SpeechModel(model) is Kokoro or Chatterbox;
    public bool IsTranscriptionModel(string model) => model is Whisper or "whisper-1" or "whisper-turbo" or "whisper-large-v3-turbo"
        or "whisper-large-v3" or "openai/whisper-large-v3";

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, false, headers, ct);

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, true, headers, ct);

    private async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, bool streaming, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = Read(Id, request.AdditionalProperties, SpeechControls);
        var options = Read(Id, request.AdditionalProperties, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        var format = StringOption(options, "response_format") ?? request.ResponseFormat ?? "wav";
        format = format switch { "audio/wav" => "wav", "audio/pcm" or "application/octet-stream" => "pcm", _ => format };
        if (format is not ("wav" or "pcm")) throw new ProviderRequestException("FastInfra speech supports WAV or PCM output.", 422);
        Set(body, "model", request.Model);
        Set(body, "input", request.Input);
        Set(body, "response_format", format);
        if ((StringOption(options, "voice") ?? request.Voice) is { Length: > 0 } voice) Set(body, "voice", voice);
        if (options.TryGetValue("speed", out var speed)) body["speed"] = speed;
        else if (request.Speed is { } rate) Set(body, "speed", rate);
        if (streaming) Set(body, "stream", true);
        using var client = CreateClient();
        var key = ApiKey();
        using var message = NativeHttp.Post("audio/speech", body, Bearer(key), headers, Json, "audio/*, application/octet-stream");
        using var response = await NativeHttp.SendAsync(client, message, ct);
        return HttpSpeechAudio.Take(response, Id, HttpSpeechAudio.Headers(response, key, SpeechHeaders), format, 24_000, "pcm16");
    }

    public Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (audio.CanSeek) CheckFileLength(audio.Length - audio.Position);
        return Transcriptions.TranscribeAsync(model, audio, mediaType, fileName, language, options, headers, ct);
    }

    public Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Files.Count != 1 || request.Files.GetFile("file") is not { } file)
            throw new ProviderRequestException("Expected one nonempty audio file.");
        CheckFileLength(file.Length);
        if (request["stream"] == "true") throw new ProviderRequestException("FastInfra HTTP transcription is file-only and does not stream.", 422);
        return Transcriptions.NativeAsync(model, request, headers, ct);
    }

    private static void CheckFileLength(long length)
    {
        if (length <= 0) throw new ProviderRequestException("Audio must not be empty.");
        if (length > MaxAudioBytes) throw new ProviderRequestException("FastInfra transcription files are limited to 25 MB.", 413);
    }
}
