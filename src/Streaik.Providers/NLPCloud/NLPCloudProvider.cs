using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class NLPCloudRegistration
{
    public static IServiceCollection AddNLPCloud(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, NLPCloudProvider.Id, "https://api.nlpcloud.io/v1/");
        PublicMediaDelivery.AddClient(services, NLPCloudProvider.Assets);
        return services.AddProvider<NLPCloudProvider>(NLPCloudProvider.Id);
    }
}

internal sealed partial class NLPCloudProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IChatCompletionsProvider, IModelListingProvider, INativeChatOptionsProvider, IChatAudioRoutingProvider, ISpeechProvider, ITranscriptionProvider, IEmbeddingMetadataProvider
{
    internal const string Id = "nlpcloud", Assets = "nlpcloud-assets";
    private const string Speech = "speech-t5", Asr = "whisper/asr", Translation = "nllb-200-3-3b/translate-to/";
    private const int MediaLimit = 32 * 1024 * 1024;
    private static readonly string[] ChatModels = ["gpt-oss-120b", "finetuned-llama-3-70b", "chatdolphin", "dolphin-yi-34b", "dolphin-mixtral-8x7b", "llama-3-1-405b"];
    private static readonly string[] TaskModels = ["gpt-oss-120b", "finetuned-llama-3-70b", "llama-3-1-405b"];
    private static readonly Dictionary<string, (string Name, string Field, bool AllModels)> Tasks = new(StringComparer.OrdinalIgnoreCase)
    {
        ["paraphrasing"] = ("Paraphrasing", "paraphrased_text", false), ["summarization"] = ("Summarization", "summary_text", false),
        ["intent-classification"] = ("Intent Classification", "intent", true), ["code-generation"] = ("Code Generation", "generated_code", true),
        ["gs-correction"] = ("Grammar and Spelling Correction", "correction", true), ["kw-kp-extraction"] = ("Keywords and Keyphrases Extraction", "keywords_and_keyphrases", false)
    };
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "stream", "input", "text", "instruction", "messages", "target", "url", "encoded_file" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id))) yield break;
        foreach (var id in ChatModels) { ct.ThrowIfCancellationRequested(); yield return Model(id, id); }
        foreach (var (task, definition) in Tasks)
            foreach (var model in definition.AllModels ? ChatModels : TaskModels)
                yield return Model(model + "/" + task, model + " " + definition.Name);
        yield return Model(Speech, Speech, "speech");
        yield return Model(Asr, "whisper", "transcription");
        yield return Model("paraphrase-multilingual-mpnet-base-v2", "paraphrase-multilingual-mpnet-base-v2", "embedding");
        foreach (var (code, name) in TranslationLanguages) yield return Model(Translation + code, "nllb-200-3-3b Translate to " + name);
        await Task.CompletedTask;
    }

    public bool IsSpeechModel(string model) => model.Equals(Speech, StringComparison.OrdinalIgnoreCase);
    public bool IsTranscriptionModel(string model) => model.Equals(Asr, StringComparison.OrdinalIgnoreCase);
    private static Model Model(string id, string name, string type = "language") => new() { Id = id, Name = name, OwnedBy = "NLPCloud", Type = type };
    private static Action<HttpRequestHeaders> Auth(string key) => headers => headers.Authorization = new("Token", key);

    public async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var plan = PlanChat(request, false);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var result = await NativeHttp.PostAsync<object, JsonElement>(client, plan.Path, plan.Payload, Auth(key), headers, Json, ct);
        return Completion(request.Model, plan, result, key);
    }

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var plan = PlanChat(request, true);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var message = new HttpRequestMessage(HttpMethod.Post, plan.Path) { Content = JsonContent.Create(plan.Payload, options: Json) };
        Auth(key)(message.Headers);
        NativeHttp.ApplyHeaders(message, headers);
        using var response = await NativeHttp.SendAsync(client, message, ct);
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (!plan.Stream || mediaType is "application/json" or null)
        {
            yield return NativeTextTask.Completed(Completion(request.Model, plan, await NativeHttp.ReadAsync<JsonElement>(response, Json, ct), key));
            yield break;
        }
        var id = $"chatcmpl_{Guid.NewGuid():N}";
        var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var characters = 0;
        await foreach (var text in ReadChatbotAsync(response, mediaType == "text/event-stream", ct))
        {
            if (characters + (long)text.Length > 1024 * 1024) throw new IOException("NLPCloud chatbot output is too large.");
            yield return new() { Id = id, Model = request.Model, Created = created,
                Choices = [new() { Index = 0, Delta = new() { Role = characters == 0 ? "assistant" : null, Content = text } }] };
            characters += text.Length;
        }
        if (characters == 0) throw new IOException("NLPCloud returned an empty chatbot stream.");
        yield return new() { Id = id, Model = request.Model, Created = created, Choices = [new() { Index = 0, FinishReason = "stop", Delta = new() }],
            AdditionalProperties = NativeTextTask.Metadata(Id, new { endpoint = plan.Path, headers = NativeHttp.SafeResponseMetadataHeaders(response) }) };
    }

    private static ChatCompletion Completion(string model, ChatPlan plan, JsonElement result, string key)
    {
        var value = Property(result, plan.Field);
        var text = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString()!,
            JsonValueKind.Array or JsonValueKind.Object => value.GetRawText(),
            _ => throw new JsonException("NLPCloud returned no task result.")
        };
        return NativeTextTask.Result(model, Id, text, new { endpoint = plan.Path, response = NativeMediaOptions.SafeResult(result, key) });
    }

    private static ChatPlan PlanChat(ChatCompletionOptions request, bool stream)
    {
        NativeTextTask.Validate(request);
        var payload = NativeMediaOptions.Read(Id, request.AdditionalProperties, Controls);
        var messages = request.Messages.Select(message => (message.Role, Text: NativeTextTask.Text(message.Content))).ToArray();
        var latest = System.Array.FindLastIndex(messages, message => message.Role == "user");
        var model = request.Model;
        if (model.StartsWith(Translation, StringComparison.OrdinalIgnoreCase))
        {
            var target = model[Translation.Length..];
            if (!TranslationLanguages.ContainsKey(target)) throw new ProviderRequestException("Invalid NLPCloud translation target.");
            NativeMediaOptions.Set(payload, "text", RequireText(latest < 0 ? string.Join('\n', messages.Select(message => message.Text)) : messages[latest].Text));
            NativeMediaOptions.Set(payload, "target", target);
            payload.TryAdd("source", JsonSerializer.SerializeToElement(""));
            return new(Path("nllb-200-3-3b/translation", payload, false), "translation_text", payload, false);
        }
        var parts = model.Split('/');
        if (parts.Length > 2 || !ValidSegment(parts[0])) throw new ProviderRequestException("Invalid NLPCloud model.");
        if (parts.Length == 2 && !parts[1].Equals("chatbot", StringComparison.OrdinalIgnoreCase))
        {
            if (!Tasks.TryGetValue(parts[1], out var definition)) throw new ProviderRequestException("Unknown NLPCloud task model.");
            var task = parts[1].ToLowerInvariant();
            NativeMediaOptions.Set(payload, task == "code-generation" ? "instruction" : "text",
                RequireText(latest < 0 ? string.Join('\n', messages.Select(message => message.Text)) : messages[latest].Text));
            return new(Path(parts[0] + "/" + task, payload, true), definition.Field, payload, false);
        }
        if (latest < 0) throw new ProviderRequestException("NLPCloud chatbot requires user input.");
        var history = new List<object>();
        string? pending = null;
        foreach (var (role, text) in messages.Take(latest))
        {
            if (role == "user") pending = text;
            else if (role == "assistant")
            {
                if (!string.IsNullOrWhiteSpace(pending) && !string.IsNullOrWhiteSpace(text)) history.Add(new { input = pending, response = text });
                pending = null;
            }
        }
        NativeMediaOptions.Set(payload, "input", RequireText(messages[latest].Text));
        var context = string.Join('\n', messages.Where(message => message.Role is "system" or "developer").Select(message => message.Text));
        if (context.Length > 0) payload.TryAdd("context", JsonSerializer.SerializeToElement(context));
        payload.TryAdd("history", JsonSerializer.SerializeToElement(history));
        NativeMediaOptions.Set(payload, "stream", stream);
        return new(Path(parts[0] + "/chatbot", payload, true), "response", payload, stream);
    }

    private static async IAsyncEnumerable<string> ReadChatbotAsync(HttpResponseMessage response, bool sse, [EnumeratorCancellation] CancellationToken ct)
    {
        const string done = "[DONE]";
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        if (sse)
        {
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) continue;
                var text = (line.StartsWith("data: ", StringComparison.OrdinalIgnoreCase) ? line[6..] : line[5..]).Replace("\0", "", StringComparison.Ordinal);
                var end = text.IndexOf(done, StringComparison.OrdinalIgnoreCase);
                if (end >= 0) { if (end > 0) yield return text[..end]; yield break; }
                if (text.Length > 0) yield return text;
            }
            yield break;
        }
        // Legacy streams are text, optionally NUL separated; the terminator may span reads.
        var buffer = new char[4096];
        var pending = "";
        while (await reader.ReadAsync(buffer, ct) is > 0 and var count)
        {
            var text = pending + new string(buffer, 0, count).Replace("\0", "", StringComparison.Ordinal);
            var end = text.IndexOf(done, StringComparison.OrdinalIgnoreCase);
            if (end >= 0) { if (end > 0) yield return text[..end]; yield break; }
            var keep = Math.Min(text.Length, done.Length - 1);
            while (keep > 0 && !done.StartsWith(text[^keep..], StringComparison.OrdinalIgnoreCase)) keep--;
            if (keep < text.Length) yield return text[..(text.Length - keep)];
            pending = keep == 0 ? "" : text[^keep..];
        }
        if (pending.Length > 0) yield return pending;
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("Unknown NLPCloud speech model.");
        var payload = NativeMediaOptions.Read(Id, request.AdditionalProperties, Controls);
        payload.Remove("language"); // This English-only speech model does not accept a language field.
        var voice = request.Voice ?? StringOption(payload, "voice") ?? "woman";
        if (voice.ToLowerInvariant() is not ("man" or "woman")) throw new ProviderRequestException("NLPCloud voice must be 'man' or 'woman'.");
        NativeMediaOptions.Set(payload, "voice", voice.ToLowerInvariant());
        NativeMediaOptions.Set(payload, "text", RequireText(request.Input));
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var raw = await NativeHttp.PostAsync<object, JsonElement>(client, Path(Speech + "/speech-synthesis", payload, true), payload, Auth(key), headers, Json, ct);
        var url = String(raw, "url") ?? throw new JsonException("NLPCloud returned no speech URL.");
        using var delivery = clients.CreateClient(Assets);
        var (data, mime) = await PublicMediaDelivery.DownloadAsync(delivery, url, "audio/wav", MediaLimit, ct);
        var content = new ByteArrayContent(Convert.FromBase64String(data));
        content.Headers.ContentType = new(mime);
        return new SpeechProviderResponse(content, NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeResult(raw, key, url)));
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => await TranscribeCoreAsync(model, "encoded_file", await BoundedBase64Async(audio, MediaLimit, ct), language, options, headers, ct);

    internal Task<TranscriptionResponse> TranscribeUrlAsync(string model, string url, string? language, IReadOnlyDictionary<string, JsonElement>? options,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") || uri.UserInfo.Length != 0)
            throw new ProviderRequestException("NLPCloud ASR requires an audio URL or inline base64.");
        // The provider, not the gateway, resolves a user-supplied URL.
        return TranscribeCoreAsync(model, "url", url, language, options, headers, ct);
    }

    private async Task<TranscriptionResponse> TranscribeCoreAsync(string model, string field, string source, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Unknown NLPCloud ASR model.");
        var payload = NativeMediaOptions.Read(Id, options, Controls);
        language = string.IsNullOrWhiteSpace(language) ? StringOption(payload, "language") : language;
        payload.Remove("language");
        NativeMediaOptions.Set(payload, field, source);
        if (language is not null) NativeMediaOptions.Set(payload, "input_language", language);
        var time = DateTime.UtcNow;
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var (raw, rawHeaders) = await NativeHttp.PostJsonAsync(client, Path(Asr, payload, true), payload, Auth(key), headers, Json, ct);
        var safe = NativeMediaOptions.SafeResult(raw, key, field == "url" ? source : null);
        var segments = Array(Property(raw, "segments")).Select(item => new TranscriptionSegment
        { Text = String(item, "text") ?? "", StartSecond = Number(item, "start") ?? 0, EndSecond = Number(item, "end") ?? 0 }).ToList();
        return new() { Text = String(raw, "text") ?? throw new JsonException("NLPCloud returned no transcript."),
            Language = String(raw, "language") ?? language, Segments = segments,
            DurationInSeconds = Number(raw, "duration") is { } duration ? duration : segments.Count > 0 ? segments.Max(segment => segment.EndSecond) : null,
            ProviderMetadata = NativeMediaOptions.Metadata(Id, safe), Response = new() { ModelId = model, Timestamp = time, Body = safe,
                Headers = NativeHttp.SafeResponseMetadataHeaders(rawHeaders).Where(header => header.Value is not null)
                    .ToDictionary(header => header.Key, header => header.Value!) } };
    }

    private static string Path(string endpoint, Dictionary<string, JsonElement> options, bool gpu)
    {
        if (options.Remove("gpu", out var rawGpu)) gpu = rawGpu.ValueKind switch
        {
            JsonValueKind.True => true, JsonValueKind.False => false, _ => throw new ProviderRequestException("NLPCloud gpu must be a boolean.")
        };
        string? language = null;
        if (options.Remove("lang", out var rawLang) && rawLang.ValueKind != JsonValueKind.Null)
            language = rawLang.ValueKind == JsonValueKind.String && ValidSegment(rawLang.GetString()!) ? rawLang.GetString()
                : throw new ProviderRequestException("NLPCloud lang must be a language code.");
        return (gpu ? "gpu/" : "") + (language is null or "en" or "eng_Latn" ? "" : language + "/") + endpoint;
    }

    private static float? Number(JsonElement row, string property) => Property(row, property) is { ValueKind: JsonValueKind.Number } value
        && value.TryGetSingle(out var number) && float.IsFinite(number) ? number : null;
    private static string? StringOption(Dictionary<string, JsonElement> options, string name) => options.GetValueOrDefault(name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    private static bool ValidSegment(string value) => value.Length is > 0 and <= 128 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    private static string RequireText(string? text) => !string.IsNullOrWhiteSpace(text) ? text : throw new ProviderRequestException("NLPCloud requires text.");
    private sealed record ChatPlan(string Path, string Field, Dictionary<string, JsonElement> Payload, bool Stream);
}
