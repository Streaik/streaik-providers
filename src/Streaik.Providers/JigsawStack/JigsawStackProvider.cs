using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class JigsawStackRegistration
{
    public static IServiceCollection AddJigsawStack(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, JigsawStackProvider.Id, "https://api.jigsawstack.com/v1/");
        return services.AddProvider<JigsawStackProvider>(JigsawStackProvider.Id);
    }
}

internal sealed class JigsawStackProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IResponsesProvider, INativeChatOptionsProvider, IEmbeddingMetadataProvider, ITranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "jigsawstack";
    private const string Translate = "translate/";
    private const string EmbeddingV2 = "embedding-v2";
    private const string SpeechToText = "speech-to-text";
    private static readonly (string Id, string Name)[] Operations =
    [
        ("summary/text", "Text Summary"), ("summary/points", "Bullet Point Summary"),
        ("web/search", "Web Search"), ("web/deep_research", "Deep Research"),
        ("sentiment", "Sentiment Analysis"), ("prediction", "Time-Series Prediction"),
        ("text-to-sql", "Text to SQL"), ("classification", "Classification")
    ];
    private static readonly (string Code, string Name)[] Languages =
    [
        ("af", "Afrikaans"), ("am", "Amharic"), ("ar", "Arabic"), ("as", "Assamese"), ("az", "Azerbaijani"),
        ("ba", "Bashkir"), ("be", "Belarusian"), ("bg", "Bulgarian"), ("bn", "Bengali"), ("bo", "Tibetan"),
        ("br", "Breton"), ("bs", "Bosnian"), ("ca", "Catalan"), ("ch", "Chamorro"), ("co", "Corsican"),
        ("cs", "Czech"), ("cy", "Welsh"), ("da", "Danish"), ("de", "German"), ("dv", "Divehi"),
        ("dz", "Dzongkha"), ("el", "Greek"), ("en", "English"), ("es", "Spanish"), ("et", "Estonian"),
        ("eu", "Basque"), ("fa", "Persian"), ("fi", "Finnish"), ("fr", "French"), ("he", "Hebrew"),
        ("hi", "Hindi"), ("id", "Indonesian"), ("it", "Italian"), ("ja", "Japanese"), ("jv", "Javanese"),
        ("ko", "Korean"), ("mr", "Marathi"), ("ms", "Malay"), ("nl", "Dutch"), ("pl", "Polish"),
        ("pt", "Portuguese"), ("ru", "Russian"), ("sv", "Swedish"), ("ta", "Tamil"), ("te", "Telugu"),
        ("th", "Thai"), ("tr", "Turkish"), ("uk", "Ukrainian"), ("ur", "Urdu"), ("vi", "Vietnamese"),
        ("zh", "Chinese"), ("zu", "Zulu")
    ];
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase)
    { "model", "stream", "text", "query", "type", "target_language", "prompt", "sql_schema", "database", "file_store_key",
        "dataset", "labels", "multiple_labels", "task" };
    private static readonly HashSet<string> EmbeddingControls = new(StringComparer.OrdinalIgnoreCase)
    { "model", "input", "encoding_format", "dimensions", "user", "text", "url", "file_store_key", "type" };
    private static readonly HashSet<string> TranscriptionControls = new(StringComparer.OrdinalIgnoreCase)
    { "model", "file", "audio" };

    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct)
        => (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id)) ? Enumerable.Empty<Model>() : Operations.Select(op =>
            new Model { Id = op.Id, Name = op.Name, Type = "language", OwnedBy = "JigsawStack" }).Concat(Languages.Select(language =>
            new Model { Id = Translate + language.Code, Name = "Translate to " + language.Name, Type = "language",
                OwnedBy = "JigsawStack", Tags = ["translate", language.Code] })).Concat(
            [new Model { Id = EmbeddingV2, Name = "Embedding v2", Type = "embedding", OwnedBy = "JigsawStack" },
             new Model { Id = SpeechToText, Name = "Speech to Text", Type = "transcription", OwnedBy = "JigsawStack" }])).ToAsyncEnumerable();

    public bool IsSpeechModel(string model) => false;
    public bool IsTranscriptionModel(string model) => string.Equals(model, SpeechToText, StringComparison.OrdinalIgnoreCase);

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (text, raw) = await ExecuteAsync(request, headers, ct);
        var writer = new AgentResponses(request.Model!, Id);
        writer.Add(writer.Message(text));
        return writer.Complete(raw);
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        // These upstream endpoints return a single JSON document, not a token stream.
        var (text, raw) = await ExecuteAsync(request, headers, ct);
        var writer = new AgentResponses(request.Model!, Id);
        yield return writer.Created();
        foreach (var part in writer.Text(text)) yield return part;
        yield return writer.Finished(raw);
    }

    public async Task<OpenAIEmbeddingResponse> EmbedAsync(OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => (await EmbedWithMetadataAsync(request, headers, ct)).Result;

    public async Task<(OpenAIEmbeddingResponse Result, JsonElement Body, Dictionary<string, string?> Headers)> EmbedWithMetadataAsync(
        OpenAIEmbeddingRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!string.Equals(request.Model, EmbeddingV2, StringComparison.OrdinalIgnoreCase))
            throw new ProviderRequestException($"JigsawStack embeddings require model '{EmbeddingV2}'.");
        if (request.User is not null) throw new ProviderRequestException("JigsawStack embeddings do not support user.");
        if (!string.IsNullOrWhiteSpace(request.EncodingFormat))
            throw new ProviderRequestException("JigsawStack embeddings do not support encoding_format.");

        var basePayload = NativeMediaOptions.Read(Id, request.AdditionalProperties, EmbeddingControls);
        if (request.Dimensions is { } dimensions) NativeMediaOptions.Set(basePayload, "dimensions", dimensions);
        var hasText = HasOption(basePayload, "text");
        var hasUrl = HasOption(basePayload, "url");
        var hasStoreKey = HasOption(basePayload, "file_store_key");
        var hasSource = hasText || hasUrl || hasStoreKey;
        if (!HasOption(basePayload, "type"))
        {
            if (hasUrl || hasStoreKey)
                throw new ProviderRequestException("JigsawStack embeddings require 'type' when using url or file_store_key input.");
            NativeMediaOptions.Set(basePayload, "type", "text");
        }

        var inputs = Inputs(request.Input);
        if (hasSource && inputs.Length > 1)
            throw new ProviderRequestException("JigsawStack embeddings accept one gateway input when native source fields are supplied.");
        if (!hasSource && inputs.Length == 0)
            throw new ProviderRequestException("JigsawStack embeddings require text input or native source fields.");

        var payloads = hasSource
            ? [basePayload]
            : inputs.Select(input =>
            {
                var payload = new Dictionary<string, JsonElement>(basePayload, StringComparer.OrdinalIgnoreCase);
                NativeMediaOptions.Set(payload, "text", input);
                return payload;
            }).ToArray();

        using var client = clients.CreateClient(Id);
        var key = RequiredKey(credentials, Id);
        var data = new List<OpenAIEmbeddingData>();
        var responses = new List<JsonElement>();
        Dictionary<string, string?> responseHeaders = [];
        var promptTokens = 0;
        var totalTokens = 0;
        for (var index = 0; index < payloads.Length; index++)
        {
            var (body, upstream) = await NativeHttp.PostJsonAsync(client, "v2/embedding", payloads[index], h => h.Add("x-api-key", key), headers, Json, ct);
            responseHeaders = NativeHttp.SafeResponseMetadataHeaders(upstream);
            var safe = NativeMediaOptions.SafeResult(body, key);
            responses.Add(safe);
            if (Property(safe, "success").ValueKind == JsonValueKind.False)
                throw new ProviderRequestException("JigsawStack embeddings request failed.");
            if (Property(safe, "embeddings") is not { ValueKind: JsonValueKind.Array } embeddings || embeddings.GetArrayLength() == 0)
                throw new JsonException("JigsawStack did not return embeddings.");
            var vector = embeddings.EnumerateArray().FirstOrDefault(item => item.ValueKind == JsonValueKind.Array);
            if (vector.ValueKind != JsonValueKind.Array || vector.GetArrayLength() == 0)
                throw new JsonException("JigsawStack returned an invalid embedding vector.");
            data.Add(new() { Index = index, Embedding = vector });
            promptTokens += Int(Property(safe, "_usage"), "input_tokens") ?? 0;
            totalTokens += Int(Property(safe, "_usage"), "total_tokens") ?? 0;
        }

        var metadata = responses.Count == 1
            ? responses[0]
            : JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["model"] = request.Model,
                ["responses"] = responses
            }, Json);
        return (new()
        {
            Object = "list",
            Model = request.Model,
            Data = data.ToArray(),
            Usage = new() { PromptTokens = promptTokens, TotalTokens = totalTokens }
        }, metadata, responseHeaders);
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model))
            throw new ProviderRequestException($"JigsawStack transcription requires model '{SpeechToText}'.");

        var fields = NativeMediaOptions.Read(Id, options, TranscriptionControls);
        if (!string.IsNullOrWhiteSpace(language) && !HasOption(fields, "language"))
            fields["language"] = ToElement(language.Trim());
        if (TryReadBoolean(fields, "stream", out var stream) && stream)
            throw new ProviderRequestException("JigsawStack streaming transcription is not supported on this endpoint.");
        if (TryReadString(fields, "webhook_url", out var webhook) && !string.IsNullOrWhiteSpace(webhook))
            throw new ProviderRequestException("JigsawStack webhook transcription is not supported on this endpoint.");

        var hasUrl = TryReadString(fields, "url", out var url) && !string.IsNullOrWhiteSpace(url);
        var hasStoreKey = TryReadString(fields, "file_store_key", out var key) && !string.IsNullOrWhiteSpace(key);
        if (hasUrl && hasStoreKey)
            throw new ProviderRequestException("JigsawStack transcription accepts either url or file_store_key, not both.");

        using var client = clients.CreateClient(Id);
        var apiKey = RequiredKey(credentials, Id);
        JsonElement body;
        Dictionary<string, string> responseHeaders;
        if (hasUrl || hasStoreKey)
        {
            var (raw, upstream) = await NativeHttp.PostJsonAsync(client, "ai/transcribe", fields, h => h.Add("x-api-key", apiKey), headers, Json, ct);
            body = raw;
            responseHeaders = NativeHttp.SafeResponseMetadataHeaderValues(upstream);
        }
        else
        {
            using var form = new MultipartFormDataContent();
            AddFile(form, "file", audio, mediaType, fileName);
            foreach (var (name, value) in fields.Where(field => field.Value.ValueKind != JsonValueKind.Null))
                form.Add(new StringContent(FormValue(value), Encoding.UTF8), name);
            using var requestMessage = new HttpRequestMessage(HttpMethod.Post, "ai/transcribe") { Content = form };
            requestMessage.Headers.Add("x-api-key", apiKey);
            NativeHttp.ApplyHeaders(requestMessage, headers);
            using var response = await NativeHttp.SendAsync(client, requestMessage, ct);
            body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
            responseHeaders = NativeHttp.SafeResponseMetadataHeaders(response);
        }

        var safe = NativeMediaOptions.SafeResult(body, apiKey);
        if (Property(safe, "success").ValueKind == JsonValueKind.False)
            throw new ProviderRequestException("JigsawStack transcription request failed.");
        var text = String(safe, "text") ?? throw new JsonException("JigsawStack did not return transcription text.");
        var segments = ParseSegments(safe);
        return new()
        {
            Text = text,
            Language = String(safe, "language_detected") ?? language,
            DurationInSeconds = segments.Length == 0 ? null : segments.Max(segment => segment.EndSecond),
            Segments = segments,
            ProviderMetadata = new() { [Id] = safe },
            Response = new() { ModelId = model, Body = safe, Headers = responseHeaders, Timestamp = DateTime.UtcNow }
        };
    }

    private async Task<(string Text, JsonElement Raw)> ExecuteAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var choice = request.ToolChoice is JsonElement { ValueKind: JsonValueKind.String } element ? element.GetString() : request.ToolChoice as string;
        if (request.Tools?.Any() == true || request.ToolChoice is not null && choice is not ("auto" or "none")
            || request.PreviousResponseId is not null || request.Text is not null)
            throw new ProviderRequestException("JigsawStack operations do not support tools, response formats, or stored conversation references.", 422);

        var model = (request.Model ?? "").Trim().ToLowerInvariant();
        var target = model.StartsWith(Translate, StringComparison.Ordinal) ? model[Translate.Length..] : null;
        var path = model switch
        {
            "summary/text" or "summary/points" => "ai/summary",
            "web/search" => "web/search",
            "web/deep_research" => "web/deep_research",
            "sentiment" => "ai/sentiment",
            "prediction" => "ai/prediction",
            "text-to-sql" => "ai/sql",
            "classification" => "classification",
            _ when target is { Length: > 0 and <= 35 } && char.IsAsciiLetter(target[0])
                && target.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') => "ai/translate",
            _ => throw new ProviderRequestException("Unknown JigsawStack operation.", 404)
        };
        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, Controls);
        ApplyLegacyAliases(options);
        var texts = (request.Input?.Text is { } input ? [input] : (request.Input?.Items ?? []).OfType<ResponseInputMessage>()
            .Where(item => item.Role == ResponseRole.User).SelectMany(TextParts))
            .Where(text => !string.IsNullOrWhiteSpace(text)).ToArray();
        if (path == "ai/summary")
        {
            if (StringOption(options, "url") is not null && StringOption(options, "file_store_key") is not null)
                throw new ProviderRequestException("JigsawStack summary accepts one source: URL, file store key, or text.");
            if (StringOption(options, "url") is null && StringOption(options, "file_store_key") is null)
                options["text"] = ToElement(RequireText(texts));
            var points = model == "summary/points";
            options["type"] = ToElement(points ? "points" : "text");
            if (points) options.TryAdd("max_points", ToElement(3));
        }
        else if (target is not null)
        {
            RequireText(texts);
            options["text"] = texts.Length == 1 ? ToElement(texts[0]) : ToElement(texts);
            options["target_language"] = ToElement(target);
        }
        else if (path == "ai/sentiment")
        {
            options["text"] = ToElement(RequireText(texts));
        }
        else if (path == "ai/prediction")
        {
            if (!HasDatasetOption(options))
                throw new ProviderRequestException("JigsawStack prediction requires a dataset array in provider options.");
        }
        else if (path == "ai/sql")
        {
            var prompt = StringOption(options, "prompt");
            if (prompt is null) options["prompt"] = ToElement(RequireText(texts));
            else if (texts.Length > 0)
                throw new ProviderRequestException("JigsawStack text-to-sql accepts either input text or provider options prompt, not both.");
            if (StringOption(options, "sql_schema") is not null && StringOption(options, "file_store_key") is not null)
                throw new ProviderRequestException("JigsawStack text-to-sql accepts either sql_schema or file_store_key, not both.");
        }
        else if (path == "classification")
        {
            if (HasDatasetOption(options))
            {
                if (texts.Length > 0)
                    throw new ProviderRequestException("JigsawStack classification accepts either input text or provider options dataset, not both.");
            }
            else options["dataset"] = ToElement(TextDataset(texts));
            if (!HasLabelsOption(options))
                throw new ProviderRequestException("JigsawStack classification requires a labels array in provider options.");
        }
        else
        {
            options["query"] = ToElement(RequireText(texts));
            if (model == "web/deep_research" && request.MaxOutputTokens is { } max)
                options.TryAdd("max_output_tokens", ToElement(max));
        }

        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var (raw, _) = await NativeHttp.PostJsonAsync(client, path, options, h => h.Add("x-api-key", key), headers, Json, ct);
        var safe = NativeMediaOptions.SafeResult(raw, key);
        if (Property(safe, "success").ValueKind == JsonValueKind.False)
            throw new ProviderRequestException("JigsawStack did not complete the request.", 502);
        var text = path switch
        {
            "ai/summary" => Display(Property(safe, "summary"), prefix: "- "),
            "ai/translate" => Display(Property(safe, "translated_text")),
            "ai/sentiment" => Display(Property(safe, "sentiment")),
            "ai/prediction" => Display(Property(safe, "prediction"), prefix: "- "),
            "ai/sql" => Display(Property(safe, "sql")),
            "classification" => ClassificationText(Property(safe, "predictions")),
            _ => SearchText(safe)
        };
        return (text ?? safe.GetRawText(), safe);
    }

    private static IEnumerable<string> TextParts(ResponseInputMessage message)
        => message.Content.Text is { } text ? [text] : (message.Content.Parts ?? []).Select(part => part is InputTextPart value
            ? value.Text : throw new ProviderRequestException("JigsawStack accepts text input only.", 422));

    private static string RequireText(string[] texts) => texts.Length != 0 ? string.Join('\n', texts)
        : throw new ProviderRequestException("JigsawStack requires user text.");

    private static string[] Inputs(JsonElement input) => input.ValueKind switch
    {
        JsonValueKind.String when !string.IsNullOrWhiteSpace(input.GetString()) => [input.GetString()!],
        JsonValueKind.Array => input.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String ? item.GetString()
            : throw new ProviderRequestException("JigsawStack embeddings require string inputs."))
            .Select(text => !string.IsNullOrWhiteSpace(text) ? text! : throw new ProviderRequestException("JigsawStack embeddings require non-empty input strings."))
            .ToArray(),
        JsonValueKind.Null or JsonValueKind.Undefined => [],
        _ => throw new ProviderRequestException("JigsawStack embeddings require string inputs.")
    };

    private static bool HasOption(Dictionary<string, JsonElement> options, string name)
        => options.Keys.Any(key => key.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static bool HasDatasetOption(Dictionary<string, JsonElement> options)
        => options.TryGetValue("dataset", out var value) && value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > 0;

    private static bool HasLabelsOption(Dictionary<string, JsonElement> options)
        => options.TryGetValue("labels", out var value) && value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > 0;

    private static object[] TextDataset(string[] texts)
        => texts.Length != 0
            ? texts.Where(text => !string.IsNullOrWhiteSpace(text)).Select(text => new { type = "text", value = text }).ToArray<object>()
            : throw new ProviderRequestException("JigsawStack requires user text.");

    private static string? StringOption(Dictionary<string, JsonElement> options, string name)
        => options.GetValueOrDefault(name) switch
        {
            { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => null,
            { ValueKind: JsonValueKind.String } value when !string.IsNullOrWhiteSpace(value.GetString()) => value.GetString(),
            _ => throw new ProviderRequestException($"JigsawStack option '{name}' must be a nonempty string.")
        };

    private static void ApplyLegacyAliases(Dictionary<string, JsonElement> options)
    {
        (string Alias, string Native)[] aliases =
        [
            ("summaryUrl", "url"), ("summaryFileStoreKey", "file_store_key"), ("summaryMaxPoints", "max_points"),
            ("summaryMaxCharacters", "max_characters"), ("currentLanguage", "current_language"), ("safeSearch", "safe_search"),
            ("spellCheck", "spell_check"), ("maxDepth", "max_depth"), ("maxBreadth", "max_breadth"),
            ("maxOutputTokens", "max_output_tokens"), ("targetOutputTokens", "target_output_tokens")
        ];
        foreach (var (alias, native) in aliases)
            if (options.Remove(alias, out var value)) options.TryAdd(native, value);
    }

    private static JsonElement ToElement<T>(T value) => JsonSerializer.SerializeToElement(value, Json);

    private static string? Display(JsonElement value, string prefix = "") => value.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Array => string.Join('\n', value.EnumerateArray().Select(item => prefix + Display(item))),
        _ => value.GetRawText()
    };

    private static string? SearchText(JsonElement raw)
    {
        var sections = new List<string>();
        foreach (var field in new[] { "results", "answer" })
            if (Display(Property(raw, field)) is { Length: > 0 } text) sections.Add(text);
        var sources = Array(Property(raw, "sources")).Select(source => source.ValueKind == JsonValueKind.String ? source.GetString()
            : string.Join(" — ", new[] { String(source, "title"), String(source, "url"), String(source, "description") }
                .Where(text => !string.IsNullOrWhiteSpace(text))))
            .Where(text => !string.IsNullOrWhiteSpace(text)).Take(10).Select(text => "- " + text).ToArray();
        if (sources.Length > 0) sections.Add("Sources:\n" + string.Join('\n', sources));
        return sections.Count > 0 ? string.Join("\n\n", sections) : null;
    }

    private static string? ClassificationText(JsonElement predictions)
    {
        if (predictions.ValueKind != JsonValueKind.Array) return null;
        var rows = predictions.EnumerateArray().Select(prediction => prediction.ValueKind switch
        {
            JsonValueKind.String => prediction.GetString(),
            JsonValueKind.Array => string.Join(", ", prediction.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString()).Where(item => !string.IsNullOrWhiteSpace(item))),
            _ => prediction.GetRawText()
        }).Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => "- " + value).ToArray();
        return rows.Length == 0 ? null : string.Join('\n', rows);
    }

    private static int? Int(JsonElement item, string name)
        => Property(item, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) ? number : null;

    private static bool TryReadString(Dictionary<string, JsonElement> options, string name, out string? value)
    {
        value = null;
        if (!options.TryGetValue(name, out var item) || item.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return false;
        if (item.ValueKind != JsonValueKind.String)
            throw new ProviderRequestException($"JigsawStack option '{name}' must be a string.");
        value = item.GetString();
        return true;
    }

    private static bool TryReadBoolean(Dictionary<string, JsonElement> options, string name, out bool value)
    {
        value = false;
        if (!options.TryGetValue(name, out var item) || item.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return false;
        value = item.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String => item.GetString()?.Trim().ToLowerInvariant() switch
            {
                "true" or "1" => true,
                "false" or "0" => false,
                _ => throw new ProviderRequestException($"JigsawStack option '{name}' must be a boolean.")
            },
            JsonValueKind.Number when item.TryGetInt32(out var number) && number is 0 or 1 => number == 1,
            _ => throw new ProviderRequestException($"JigsawStack option '{name}' must be a boolean.")
        };
        return true;
    }

    private static string FormValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString()!,
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => value.GetRawText()
    };

    private static TranscriptionSegment[] ParseSegments(JsonElement body)
    {
        var parts = Array(Property(body, "chunks"));
        if (!parts.Any()) parts = Array(Property(body, "speakers"));
        return parts.Select(part =>
        {
            var times = Array(Property(part, "timestamp")).ToArray();
            var start = times.Length > 0 && times[0].ValueKind == JsonValueKind.Number && times[0].TryGetDouble(out var from) ? from : 0;
            var end = times.Length > 1 && times[1].ValueKind == JsonValueKind.Number && times[1].TryGetDouble(out var to) ? to : start;
            return new TranscriptionSegment { Text = String(part, "text") ?? "", StartSecond = start, EndSecond = end };
        }).ToArray();
    }
}
