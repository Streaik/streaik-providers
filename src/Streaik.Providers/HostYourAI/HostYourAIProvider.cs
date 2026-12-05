using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.HostYourAI;

public static class HostYourAIRegistration
{
    public static IServiceCollection AddHostYourAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, HostYourAIProvider.Id, "https://hostyourai.com/api/v1/");
        return services.AddProvider<HostYourAIProvider>(HostYourAIProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed class HostYourAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), IMessagesProvider, ISpeechProvider, IStreamingSpeechEventsProvider
{
    internal const string Id = "hostyourai";
    private readonly BearerTextEndpoints _messages = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01");
    private static readonly HashSet<string> SpeechControls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "voice", "response_format", "speed", "instructions", "stream_format", "stream" };

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _messages.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _messages.StreamMessageAsync(request, headers, ct);

    protected override JsonElement EmbeddingMetadataBody(JsonElement body) => NativeMediaOptions.SafeResult(body, ApiKey());

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var payload = SpeechPayload(request, "audio");
        var auth = ChatAuth();
        return SpeechWire.SendAsync(CreateClient(), Id, payload, auth, headers, SpeechWire.Format(request.ResponseFormat), false, ct);
    }

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => StreamSpeechCoreAsync(request, false, headers, ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Text is not { Length: > 0 } || request.Text.Any(part => part is null || part.Type != "text" || part.Text is null))
            throw new ProviderRequestException("HostYourAI speech requires text parts.");
        var voice = request.Voice ?? request.Text.Select(part => part.Voice).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        if (request.Text.Any(part => part.Voice is { } partVoice && partVoice != voice))
            throw new ProviderRequestException("HostYourAI speech supports one voice per request.", 422);
        var options = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, SpeechControls);
        foreach (var part in request.Text)
            foreach (var (name, value) in NativeMediaOptions.ReadScoped(Id, part.ProviderOptions, SpeechControls)) options[name] = value;
        return StreamSpeechCoreAsync(new AudioSpeechRequest { Model = request.Model, Input = string.Concat(request.Text.Select(part => part.Text)),
            Voice = voice, ResponseFormat = request.OutputFormat?.Type, Speed = request.Speed, Instructions = request.Instructions,
            AdditionalProperties = options }, request.IncludeRawChunks == true, headers, ct);
    }

    private async IAsyncEnumerable<StreamingSpeechPart> StreamSpeechCoreAsync(AudioSpeechRequest request, bool includeRaw,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var key = ApiKey();
        var payload = SpeechPayload(request, "sse");
        var format = SpeechWire.Format(request.ResponseFormat);
        using var upstream = await SpeechWire.SendAsync(CreateClient(), Id, payload, Bearer(key), headers, format, true, ct);
        if (upstream.Content.Headers.ContentType?.MediaType != "text/event-stream") throw new IOException("Expected HostYourAI speech events.");
        var metadata = (upstream as SpeechProviderResponse)?.ProviderMetadata?.GetValueOrDefault(Id) ?? default;
        var safeHeaders = Property(metadata, "headers").Deserialize<Dictionary<string, string>>(Json);
        yield return new SpeechStreamStartPart();
        yield return new SpeechResponseMetadataPart { ModelId = request.Model, Timestamp = DateTime.UtcNow, Headers = safeHeaders };
        var audioFormat = new AudioFormat { Type = format == "mp3" ? "audio/mpeg" : $"audio/{format}" };
        await foreach (var part in NativeHttp.ReadSseAsync<JsonElement>(upstream, Json,
            value => String(value, "type") is "speech.audio.done" or "error", ct))
        {
            if (String(part, "type") == "error") throw new IOException("HostYourAI speech stream failed.");
            if (includeRaw) yield return new SpeechRawPart { RawValue = NativeMediaOptions.SafeResult(part, key) };
            if (String(part, "type") == "speech.audio.delta" && String(part, "audio") is { Length: > 0 } audio)
                yield return new SpeechAudioPart { Audio = audio, AudioFormat = audioFormat };
            if (String(part, "type") == "speech.audio.done")
            {
                var safe = NativeMediaOptions.SafeResult(part, key);
                var usage = Property(safe, "usage");
                yield return new SpeechFinishPart { ProviderMetadata = NativeMediaOptions.Metadata(Id, safe),
                    Usage = usage.ValueKind == JsonValueKind.Object ? new StreamingSpeechUsage
                    {
                        InputTokens = Count(usage, "input_tokens"), OutputTokens = Count(usage, "output_tokens"),
                        Raw = usage.EnumerateObject().ToDictionary(field => field.Name, field => field.Value)
                    } : null };
                yield break;
            }
        }
        throw new IOException("HostYourAI speech stream ended without completion.");
    }

    private static long? Count(JsonElement usage, string name)
        => Property(usage, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var count) && count >= 0 ? count : null;

    private static Dictionary<string, JsonElement> SpeechPayload(AudioSpeechRequest request, string wireFormat)
    {
        var payload = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true);
        NativeMediaOptions.Set(payload, "stream_format", wireFormat);
        return payload;
    }
}
