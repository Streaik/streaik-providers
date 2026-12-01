using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class DepazaProviderRegistration
{
    public static IServiceCollection AddDepaza(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, DepazaProvider.Id, "https://depaza.eu/v1/");
        return services.AddProvider<DepazaProvider>(DepazaProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class DepazaProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), IMessagesProvider, INativeChatOptionsProvider, ITranscriptionProvider
{
    internal const string Id = "depaza";
    private const string Transcriber = "transcribe";
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01");
    private static readonly HashSet<string> TranscriptionFields = new(StringComparer.OrdinalIgnoreCase)
        { "audio", "file", "model", "stream", "response_format", "timestamp_granularities", "timestamp_granularities[]" };

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { Length: > 0 } key || string.IsNullOrWhiteSpace(key)) yield break;
        var result = await FetchModelsAsync(key, ct);
        foreach (var item in Array(Property(result, "data")))
        {
            if (String(item, "id") is not { Length: > 0 } model || model is Transcriber or "depaza/transcribe") continue;
            yield return new Model
            {
                Id = model, Name = String(item, "name") ?? model, Type = String(item, "type") ?? "language",
                OwnedBy = String(item, "owned_by") ?? Id, Description = String(item, "description"),
                ContextWindow = Integer(item, "context_window"), MaxTokens = Integer(item, "max_output_tokens"),
                Created = ProviderModelJson.ReadCreated(item)
            };
        }
        yield return new Model { Id = Transcriber, Name = Transcriber, Type = "transcription", OwnedBy = Id,
            Description = "Audio to text (EU-hosted Whisper large-v3)." };
    }

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamMessageAsync(request, headers, ct);

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = ApiKey();
        var payload = NativeMediaOptions.Read(Id, options, TranscriptionFields);
        var data = await BoundedBase64Async(audio, 32 * 1024 * 1024, ct);
        if (data.Length == 0) throw new ProviderRequestException("Depaza transcription requires audio.");
        payload["audio"] = JsonSerializer.SerializeToElement(data);
        payload.TryAdd("filename", JsonSerializer.SerializeToElement(Filename(mediaType)));
        if (!string.IsNullOrWhiteSpace(language)) payload["language"] = JsonSerializer.SerializeToElement(language);

        using var client = CreateClient();
        var (body, upstream) = await NativeHttp.PostJsonAsync(client, "transcribe", payload, Bearer(key), headers, Json, ct);
        return new()
        {
            Text = String(body, "text") ?? "", Segments = [], Warnings = [], Language = String(body, "language"),
            ProviderMetadata = NativeMediaOptions.Metadata(Id, body),
            Response = new() { ModelId = model, Timestamp = DateTime.UtcNow, Body = body,
                Headers = NativeHttp.SafeResponseMetadataHeaders(upstream).Where(pair => pair.Value is not null)
                    .ToDictionary(pair => pair.Key, pair => pair.Value!, StringComparer.OrdinalIgnoreCase) }
        };
    }

    private static int? Integer(JsonElement item, string name)
        => Property(item, name) is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out var value) ? value : null;

    private static string Filename(string mediaType) => "audio." + (mediaType.Split(';', 2)[0].Trim().ToLowerInvariant() switch
    {
        "audio/mpeg" or "audio/mp3" => "mp3",
        "audio/wav" or "audio/x-wav" or "audio/wave" => "wav",
        "audio/flac" or "audio/x-flac" => "flac",
        "audio/mp4" or "audio/x-m4a" => "m4a",
        "audio/ogg" => "ogg",
        "audio/opus" => "opus",
        "audio/aac" => "aac",
        "audio/3gpp" => "3gp",
        "audio/3gpp2" => "3g2",
        _ => "webm"
    });
}
