using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class TegeurinAIProviderRegistration
{
    public static IServiceCollection AddTegeurinAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, TegeurinAIProvider.Id, "https://tegeurin.kz/v1/");
        return services.AddProvider<TegeurinAIProvider>(TegeurinAIProvider.Id);
    }
}

internal sealed class TegeurinAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider, ISpeechProvider,
      ITranscriptionProvider, INativeAudioTranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "tegeurinai";
    private const string Listen = "tegeurin-listen", Diarization = "tegeurin-diarization";
    private static readonly HashSet<string> AudioControls = new(StringComparer.OrdinalIgnoreCase)
        { "input", "model", "audio", "file", "stream_format" };

    public override IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct)
        => StaticModelListing.ListAsync(Id, ConfiguredApiKey(), ct);

    public bool IsSpeechModel(string model) => model == "tegeurin-voice";
    public bool IsTranscriptionModel(string model) => model is Listen or Diarization;

    protected override object BuildCompatiblePayload(ChatCompletionOptions request, bool stream)
    {
        if (request.Model != "tegeurin-chat") throw new ProviderRequestException("Expected tegeurin-chat.", 422);
        var body = NativeOptionsPayload.Build(request, Id, Json, false);
        body.Remove("stream_options");
        if (body.Remove("max_completion_tokens", out var limit)) body.TryAdd("max_tokens", limit);
        return body;
    }

    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var result = await base.CompleteChatAsync(request, headers, ct);
        if (result.Usage is { AdditionalProperties: { } fields } usage
            && fields.TryGetValue("input_tokens", out var input) && fields.TryGetValue("output_tokens", out var output))
        {
            usage.PromptTokens = input.GetInt32();
            usage.CompletionTokens = output.GetInt32();
            usage.TotalTokens = usage.PromptTokens + usage.CompletionTokens;
        }
        return result;
    }

    public override IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => throw new ProviderRequestException("TegeurinAI chat supports synchronous requests only.", 422);

    // The UI protocol needs an update even for a single, completed synchronous response.
    internal async IAsyncEnumerable<ChatCompletionUpdate> CompletedChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        yield return NativeTextTask.Completed(await CompleteChatAsync(request, headers, ct));
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("Expected tegeurin-voice.", 422);
        var body = NativeMediaOptions.Read(Id, request.AdditionalProperties, AudioControls, legacyMetadata: true);
        if (request.StreamFormat is not (null or "audio") || body.GetValueOrDefault("stream").ValueKind == JsonValueKind.True)
            throw new ProviderRequestException("TegeurinAI speech returns audio bytes only.", 422);
        body.Remove("stream");
        NativeMediaOptions.Set(body, "input", request.Input);
        if (request.Voice is not null) NativeMediaOptions.Set(body, "voice", request.Voice);
        if (request.ResponseFormat is not null) NativeMediaOptions.Set(body, "response_format", request.ResponseFormat);
        if (request.Speed is not null) NativeMediaOptions.Set(body, "speed", request.Speed);
        using var client = CreateClient();
        using var content = JsonContent.Create(body, options: Json);
        return await SendAsync(client, HttpMethod.Post, "audio/speech", content, "Bearer", ApiKey(), headers, ct);
    }

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Files.Count != 1 || request.Files.GetFile("file") is not { Length: > 0 } file)
            throw new ProviderRequestException("Expected one nonempty audio file.");
        if (string.Equals(request["stream"], "true", StringComparison.OrdinalIgnoreCase))
            throw new ProviderRequestException("TegeurinAI file transcription is synchronous only.", 422);
        return await UploadAsync(model, file.OpenReadStream(), file.ContentType, file.FileName,
            request["language"], request["punctuate"], request["response_format"], request["num_speakers"], headers, ct);
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = NativeMediaOptions.Read(Id, options, AudioControls, legacyMetadata: true);
        if (fields.GetValueOrDefault("stream").ValueKind == JsonValueKind.True)
            throw new ProviderRequestException("TegeurinAI file transcription is synchronous only.", 422);
        var format = NativeMediaOptions.StringOption(fields, "response_format") ?? "verbose_json";
        var punctuate = fields.GetValueOrDefault("punctuate");
        using var response = await UploadAsync(model, audio, mediaType, fileName,
            language ?? NativeMediaOptions.StringOption(fields, "language"),
            punctuate.ValueKind == JsonValueKind.String ? punctuate.GetString() : punctuate.ToString().ToLowerInvariant(),
            format, fields.GetValueOrDefault("num_speakers").ToString(), headers, ct);
        if (model == Listen && format is "text" or "srt" or "vtt")
        {
            var text = await response.Content.ReadAsStringAsync(ct);
            return new() { Text = text, Response = new() { ModelId = model, Body = text } };
        }
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var segments = HttpFileTranscription.Timings(raw, "segments", "text").ToArray();
        return new()
        {
            Text = String(raw, "text") ?? (model == Diarization ? string.Join(" ", segments.Select(segment => segment.Text))
                : throw new JsonException("Missing TegeurinAI transcript text.")),
            Language = String(raw, "language"), DurationInSeconds = HttpFileTranscription.Number(raw, "duration"), Segments = segments,
            Usage = Property(raw, "usage") is { ValueKind: JsonValueKind.Object } usage ? usage : null,
            ProviderMetadata = NativeMediaOptions.Metadata(Id, raw), Response = new() { ModelId = model, Body = raw }
        };
    }

    private async Task<HttpResponseMessage> UploadAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, string? punctuate, string? format, string? speakers,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var form = new MultipartFormDataContent();
        AddFile(form, "file", audio, mediaType, fileName);
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Expected a TegeurinAI transcription model.", 422);
        if (model == Diarization) Add("num_speakers", speakers);
        else
        {
            Add("language", language);
            Add("punctuate", punctuate);
            Add("response_format", format);
        }
        var path = model == Diarization ? "audio/diarization" : "audio/transcriptions";
        using var client = CreateClient();
        return await SendAsync(client, HttpMethod.Post, path, form, "Bearer", ApiKey(), headers, ct);

        void Add(string name, string? value)
        {
            if (!string.IsNullOrEmpty(value)) form.Add(new StringContent(value), name);
        }
    }
}
