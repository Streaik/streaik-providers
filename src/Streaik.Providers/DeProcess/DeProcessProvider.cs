using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class DeProcessRegistration
{
    public static IServiceCollection AddDeProcess(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, DeProcessProvider.Id, "https://api.deprocess.ai/v1/");
        return services.AddProvider<DeProcessProvider>(DeProcessProvider.Id);
    }
}

internal sealed class DeProcessProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatEmbeddingProvider(clients, credentials, Id, ""), ITranscriptionProvider, IRawAudioTranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "deprocess";
    private const string Default = "default", TranscriptionModel = "transcription", EmbeddingModel = "embedding";
    private static readonly HashSet<string> AudioFields = new(StringComparer.OrdinalIgnoreCase) { "model", "audio", "file", "stream" };

    public bool IsSpeechModel(string model) => false;
    public bool IsTranscriptionModel(string model) => model == TranscriptionModel;

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        // These endpoints have no model parameter; the aliases identify the operation at the gateway only.
        yield return new() { Id = TranscriptionModel, Type = "transcription", Name = "DeProcess Transcription", OwnedBy = Id };
        yield return new() { Id = EmbeddingModel, Type = "embedding", Name = "DeProcess Embeddings", OwnedBy = Id };
        using var client = CreateClient();
        var key = OptionalApiKey();
        var catalog = await NativeHttp.GetAsync<JsonElement>(client, "models",
            string.IsNullOrWhiteSpace(key) ? static _ => { } : Bearer(key), ct);
        if (Property(catalog, "data") is not { ValueKind: JsonValueKind.Array } models) throw new JsonException("Missing DeProcess model list.");
        foreach (var model in models.EnumerateArray())
        {
            if (String(model, "id") is not { Length: > 0 } id) continue;
            yield return new() { Id = id, Type = "language", Name = String(model, "name") ?? id, OwnedBy = String(model, "owned_by") ?? Id,
                Created = ProviderModelJson.ReadCreated(model), Description = String(model, "description"),
                ContextWindow = Property(model, "context_tokens") is { ValueKind: JsonValueKind.Number } context && context.TryGetInt32(out var tokens) ? tokens : null };
        }
    }

    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        PrepareCompatibleRequest(request);
        var body = NativeOptionsPayload.Build(request, Id, Json);
        body.Remove("stream");
        body.Remove("stream_options");
        using var client = CreateClient();
        using var content = JsonContent.Create(body, options: Json);
        var result = await SubmitAsync(client, "chat/completions", content, null, headers, ct, request.Model);
        if (Property(result.Body, "choices").ValueKind != JsonValueKind.Array)
            throw new JsonException("Missing DeProcess chat completion choices.");
        var completion = result.Body.Deserialize<ChatCompletion>(Json) ?? throw new JsonException("Missing DeProcess chat completion.");
        completion.Model ??= request.Model;
        return completion;
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        var completion = await CompleteChatAsync(request, headers, ct);
        // Preserve the wire extensions at each level when converting the complete message into an SSE delta.
        var wire = JsonSerializer.SerializeToNode(completion, Json)!.AsObject();
        wire["object"] = "chat.completion.chunk";
        wire.Remove("usage");
        foreach (var choice in wire["choices"]!.AsArray().OfType<JsonObject>())
        {
            var message = choice["message"]!.DeepClone();
            if (message["tool_calls"] is JsonArray tools)
                for (var i = 0; i < tools.Count; i++) tools[i]!["index"] = i;
            choice.Remove("message");
            choice["delta"] = message;
        }
        yield return wire.Deserialize<ChatCompletionUpdate>(Json)!;
        if (completion.Usage is not null)
            yield return new() { Id = completion.Id, Created = completion.Created, Model = completion.Model, Usage = completion.Usage };
    }

    protected override Dictionary<string, JsonElement> EmbeddingPayload(OpenAIEmbeddingRequest request)
    {
        var body = base.EmbeddingPayload(request);
        if (request.Model is Default or EmbeddingModel) body.Remove("model");
        return body;
    }

    protected override async Task<(JsonElement Body, Dictionary<string, string?> Headers)> SendEmbeddingAsync(HttpClient client,
        Dictionary<string, JsonElement> body, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var content = JsonContent.Create(body, options: Json);
        var result = await SubmitAsync(client, "embeddings", content, null, headers, ct);
        return (result.Body, result.Headers.ToDictionary(pair => pair.Key, pair => (string?)pair.Value, StringComparer.OrdinalIgnoreCase));
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var body = NativeMediaOptions.Read(Id, options, AudioFields, legacyMetadata: true);
        if (language is not null) NativeMediaOptions.Set(body, "language", language);
        if (body.ContainsKey("url")) throw new ProviderRequestException("Send a transcription URL or an audio file, not both.");
        using var form = new MultipartFormDataContent();
        foreach (var (name, value) in body)
            if (value.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                form.Add(new StringContent(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText()), name);
        if (model is not (Default or TranscriptionModel)) form.Add(new StringContent(model), "model");
        AddFile(form, "file", audio, mediaType, fileName);
        using var client = CreateClient();
        var format = body.GetValueOrDefault("response_format") is { ValueKind: JsonValueKind.String } valueFormat ? valueFormat.GetString() : null;
        var result = await SubmitAsync(client, "audio/transcriptions", form, Format(format), headers, ct);
        return InferenceJob.Transcript(Id, model, language, result);
    }

    public async Task<HttpResponseMessage> TranscribeNativeAsync(string model, IFormCollection request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Files.Count != 1 || request.Files.GetFile("file") is not { Length: > 0 } file || request.ContainsKey("url"))
            throw new ProviderRequestException("Send one audio file as multipart or a URL as JSON.");
        using var form = new MultipartFormDataContent();
        foreach (var (name, values) in request)
            if (!AudioFields.Contains(name)) foreach (var value in values) form.Add(new StringContent(value ?? ""), name);
        if (model is not (Default or TranscriptionModel)) form.Add(new StringContent(model), "model");
        AddFile(form, "file", file);
        using var client = CreateClient();
        var format = Format(request["response_format"].FirstOrDefault());
        var result = await SubmitAsync(client, "audio/transcriptions", form, format, headers, ct);
        return InferenceJob.TranscriptResponse(result, format);
    }

    internal async Task<HttpResponseMessage> TranscribeUrlAsync(string model, JsonElement request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var fields = request.EnumerateObject().ToDictionary(field => field.Name, field => field.Value, StringComparer.OrdinalIgnoreCase);
        if (String(request, "url") is not { Length: > 0 } || fields.ContainsKey("file"))
            throw new ProviderRequestException("A transcription URL is required.");
        foreach (var field in AudioFields) fields.Remove(field);
        if (model is not (Default or TranscriptionModel)) NativeMediaOptions.Set(fields, "model", model);
        var format = Format(String(request, "response_format"));
        using var client = CreateClient();
        using var content = JsonContent.Create(fields, options: Json);
        var result = await SubmitAsync(client, "audio/transcriptions", content, format, headers, ct);
        return InferenceJob.TranscriptResponse(result, format);
    }

    private static string Format(string? format) => format switch
    {
        null or "" => "json", "json" or "verbose_json" or "text" or "srt" or "vtt" => format,
        _ => throw new ProviderRequestException("Unsupported DeProcess transcription response_format.")
    };

    private async Task<InferenceJob.Snapshot> SubmitAsync(HttpClient client, string path, HttpContent content, string? format,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct, string? chatModel = null)
    {
        var key = ApiKey();
        using var response = await MediaHttp.SendAsync(client, HttpMethod.Post, path, content, "Bearer", key, headers, ct);
        if (response.StatusCode != HttpStatusCode.Accepted) return await InferenceJob.ReadAsync(response, ct);
        var job = await InferenceJob.WaitAsync(client, response, "DeProcess", key, headers,
            id => format is null ? $"jobs/{id}" : $"jobs/{id}?format={format}", "done", TimeSpan.FromSeconds(2), ct);
        var result = Property(job.Body, "result");
        if (result.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) result = job.Body;
        var envelope = result;
        if (chatModel is not null && Property(result, "choices").ValueKind != JsonValueKind.Array)
        {
            var output = result.ValueKind == JsonValueKind.String ? result : Property(result, "output");
            if (Property(output, "choices").ValueKind == JsonValueKind.Array) result = output;
            else if (output.ValueKind == JsonValueKind.String)
            {
                var text = output.GetString()!;
                result = JsonSerializer.SerializeToElement(new ChatCompletion
                {
                    Id = String(job.Body, "id") ?? throw new JsonException("Missing DeProcess job ID."),
                    Model = String(envelope, "model") ?? String(job.Body, "model") ?? chatModel,
                    Created = ProviderModelJson.ReadCreated(envelope) ?? ProviderModelJson.ReadCreated(job.Body) ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    Choices = [new() { Index = 0, FinishReason = String(envelope, "finish_reason") ?? String(job.Body, "finish_reason") ?? "stop",
                        Message = new() { Role = "assistant", Content = text } }]
                }, Json);
            }
        }
        if (result.ValueKind == JsonValueKind.Object)
        {
            // Keep receipt fields without returning the job envelope as the inference result.
            var fields = result.EnumerateObject().ToDictionary(field => field.Name, field => field.Value);
            if (String(result, "status") == "done")
                foreach (var name in new[] { "status", "type", "poll", "error", "result" }) fields.Remove(name);
            foreach (var name in new[] { "id", "model", "usage", "depro", "charge_usd", "cost_usd" })
            {
                var value = Property(envelope, name);
                if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) value = Property(job.Body, name);
                if (value.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)) fields.TryAdd(name, value);
            }
            result = JsonSerializer.SerializeToElement(fields, Json);
        }
        return job with { Body = result };
    }
}
