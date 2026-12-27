using System.Globalization;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.Deepgram;

public static class DeepgramRegistration
{
    public static IServiceCollection AddDeepgram(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, DeepgramProvider.Id, "https://api.deepgram.com/");
        return services.AddProvider<DeepgramProvider>(DeepgramProvider.Id);
    }
}

public sealed class DeepgramProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IChatCompletionsProvider, ISpeechProvider, IStreamingSpeechEventsProvider, ITranscriptionProvider, IStreamingTranscriptionProvider,
      IRealtimeTokenProvider, IModelListingProvider
{
    public const string Id = "deepgram";
    private const string ThinkEndpoint = "https://agent.deepgram.com/v1/think";
    private const string ThinkFastModel = "think-fast";
    private const string PhoneLlmMiniModel = "phonellm-mini-alpha-2-fp8";
    private const string FluxSttEnModel = "flux-general-en";
    private const string FluxSttMultiModel = "flux-general-multi";
    private const string RealtimeSpeechModel = "aura-2-asteria-en";
    private static readonly HashSet<string> TranscriptionReserved = new(StringComparer.OrdinalIgnoreCase)
        { "model", "file", "response_format", "stream" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        if (string.IsNullOrWhiteSpace(credentials.GetApiKey(Id))) yield break;
        foreach (var (id, type) in new[] { (RealtimeSpeechModel, "speech"), ("aura-2-thalia-en", "speech"), ("flux-alexis-en", "speech"),
            (FluxSttEnModel, "transcription"), (FluxSttMultiModel, "transcription"), ("nova-3", "transcription"), ("nova-2", "transcription") })
        {
            ct.ThrowIfCancellationRequested();
            yield return new Model { Id = id, Name = id, Type = type, Tags = id == RealtimeSpeechModel || type == "transcription" ? ["realtime"] : null };
        }
        foreach (var id in new[] { ThinkFastModel, PhoneLlmMiniModel })
        {
            ct.ThrowIfCancellationRequested();
            yield return new Model { Id = id, Name = id, Type = "language", Tags = ["agent"] };
        }
    }

    public async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        return await NativeHttp.PostAsync<Dictionary<string, JsonElement>, ChatCompletion>(client, ThinkEndpoint, ThinkPayload(request, false),
            h => h.Authorization = new AuthenticationHeaderValue("Token", RequiredKey(credentials, Id)), headers, Json, ct);
    }

    public async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var client = clients.CreateClient(Id);
        await foreach (var part in NativeHttp.StreamAsync<Dictionary<string, JsonElement>, ChatCompletionUpdate>(client, ThinkEndpoint, ThinkPayload(request, true),
            h => h.Authorization = new AuthenticationHeaderValue("Token", RequiredKey(credentials, Id)), headers, Json, _ => false, ct))
            yield return part;
    }

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.StreamFormat is not (null or "audio") || request.Instructions is { Length: > 0 })
            throw new ProviderRequestException("Deepgram speech does not accept instructions or OpenAI SSE. Use /api/speech/stream for streamed audio.", 422);
        var model = request.Voice is { Length: > 0 } voice && (voice.StartsWith("aura-", StringComparison.Ordinal) || voice.StartsWith("flux-", StringComparison.Ordinal)) ? voice : request.Model;
        if (request.Voice is { Length: > 0 } && model == request.Model && request.Voice != model)
            throw new ProviderRequestException("Use a Deepgram Aura or Flux model ID as the voice.", 422);
        var flux = model.StartsWith("flux-", StringComparison.Ordinal);
        var nativeOptions = NativeMediaOptions.Read(Id, request.AdditionalProperties, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        var query = Options(nativeOptions, flux ? ["sample_rate", "bit_rate", "mip_opt_out", "expressivity", "tag"] : ["sample_rate", "bit_rate", "mip_opt_out", "tag"]);
        var tags = new Dictionary<string, JsonElement>();
        if (nativeOptions.TryGetValue("tag", out var tag))
        {
            if (tag.ValueKind == JsonValueKind.Array) tags["tag"] = tag;
            else if (tag.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                throw new ProviderRequestException("Deepgram tag must be a string or an array of strings.");
        }
        query["model"] = model;
        var (encoding, container, mediaType, _) = ParseSpeechFormat(request.ResponseFormat);
        query["encoding"] = encoding;
        if (container is not null) query["container"] = container;
        if (request.Speed is { } speed) query["speed"] = speed.ToString(CultureInfo.InvariantCulture);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var payload = new { text = request.Input };
        using var response = await SendAsync(client, HttpMethod.Post, (flux ? "v2/speak?" : "v1/speak?") + TranscriptionQuery(query, tags), JsonContent.Create(payload), "Token", key, headers, ct);
        var responseHeaders = NativeHttp.SafeResponseMetadataHeaders(response);
        foreach (var name in new[] { "dg-request-id", "dg-model-uuid", "dg-char-count" })
            if (response.Headers.TryGetValues(name, out var values)) responseHeaders[name] = string.Join(", ", values);
        var safeHeaders = new Dictionary<string, string>(responseHeaders, StringComparer.OrdinalIgnoreCase);
        response.Content.Headers.ContentType ??= new(mediaType);
        responseHeaders.TryAdd("Content-Type", mediaType);
        var metadata = NativeMediaOptions.SafeResult(JsonSerializer.SerializeToElement(new { headers = responseHeaders }, Json), key);
        var result = new SpeechProviderResponse(response.Content, NativeMediaOptions.Metadata(Id, metadata))
            { StatusCode = response.StatusCode, RequestBody = payload, ResponseHeaders = safeHeaders };
        foreach (var header in response.Headers) result.Headers.TryAddWithoutValidation(header.Key, header.Value);
        response.Content = null;
        return result;
    }

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => StreamSpeechCoreAsync(request, false, headers, ct);

    public IAsyncEnumerable<StreamingSpeechPart> StreamSpeechAsync(StreamingSpeechRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Text is not { Length: > 0 } || request.Text.Any(part => part?.Text is null || part.Type != "text"))
            throw new ProviderRequestException("Deepgram speech streaming requires non-empty text parts.", 422);
        var model = request.Model;
        var voice = request.Voice ?? request.Text.Select(part => part!.Voice).FirstOrDefault(candidate => !string.IsNullOrWhiteSpace(candidate));
        if (request.Text.Any(part => part!.Voice is { Length: > 0 } partVoice && partVoice != voice))
            throw new ProviderRequestException("Deepgram speech streaming supports one voice model per request.", 422);
        var options = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, NoReservedOptions);
        foreach (var part in request.Text)
            foreach (var (name, value) in NativeMediaOptions.ReadScoped(Id, part!.ProviderOptions, NoReservedOptions))
            {
                if (options.TryGetValue(name, out var existing) && !JsonElement.DeepEquals(existing, value))
                    throw new ProviderRequestException($"Deepgram option '{name}' must be consistent across speech parts.", 422);
                options[name] = value;
            }
        return StreamSpeechCoreAsync(new AudioSpeechRequest
        {
            Model = model, Voice = voice, Input = string.Concat(request.Text.Select(part => part!.Text)),
            ResponseFormat = request.OutputFormat?.Type, Instructions = request.Instructions, Speed = request.Speed, AdditionalProperties = options
        }, request.IncludeRawChunks == true, headers, ct);
    }

    private async IAsyncEnumerable<StreamingSpeechPart> StreamSpeechCoreAsync(AudioSpeechRequest request, bool includeRaw,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Input))
            throw new ProviderRequestException("Deepgram speech requires text input.", 422);
        var model = request.Voice is { Length: > 0 } voice && (voice.StartsWith("aura-", StringComparison.Ordinal) || voice.StartsWith("flux-", StringComparison.Ordinal))
            ? voice : request.Model;
        if (request.Voice is { Length: > 0 } && model == request.Model && request.Voice != model)
            throw new ProviderRequestException("Use a Deepgram Aura or Flux model ID as the voice.", 422);
        if (model.StartsWith("flux-", StringComparison.Ordinal))
        {
            using var buffered = await SpeakAsync(request, headers, ct);
            await foreach (var part in ReadBufferedSpeechAsync(buffered, model, includeRaw, ct)) yield return part;
            yield break;
        }

        var nativeOptions = NativeMediaOptions.Read(Id, request.AdditionalProperties, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        var query = Options(nativeOptions, ["sample_rate", "bit_rate", "mip_opt_out", "tag"]);
        var tags = new Dictionary<string, JsonElement>();
        if (nativeOptions.TryGetValue("tag", out var tag))
        {
            if (tag.ValueKind == JsonValueKind.Array) tags["tag"] = tag;
            else if (tag.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                throw new ProviderRequestException("Deepgram tag must be a string or an array of strings.");
        }
        var (encoding, container, mime, defaultRate) = ParseSpeechFormat(request.ResponseFormat);
        query["encoding"] = encoding;
        query["model"] = model;
        if (container is not null) query["container"] = container;
        int? sampleRate = null;
        if (query.TryGetValue("sample_rate", out var sampleRateText))
        {
            if (!int.TryParse(sampleRateText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedRate) || parsedRate <= 0)
                throw new ProviderRequestException("Deepgram sample_rate must be a positive integer.");
            sampleRate = parsedRate;
        }
        var warnings = new List<object>();
        if (!string.IsNullOrWhiteSpace(request.Instructions)) warnings.Add(new { type = "unsupported", feature = "instructions" });
        if (request.Speed is not null) warnings.Add(new { type = "unsupported", feature = "speed" });

        var key = RequiredKey(credentials, Id);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        using var client = clients.CreateClient(Id);
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Token " + key);
        foreach (var (name, value) in headers)
            if (!name.Equals("authorization", StringComparison.OrdinalIgnoreCase))
                try { socket.Options.SetRequestHeader(name, value); }
                catch (ArgumentException) { }
        var endpoint = new UriBuilder(new Uri(client.BaseAddress!, "v1/speak")) { Scheme = "wss", Query = TranscriptionQuery(query, tags) };
        try { await socket.ConnectAsync(endpoint.Uri, client, token); }
        catch (WebSocketException) { throw new HttpRequestException("Could not open Deepgram speech stream."); }

        yield return new SpeechStreamStartPart { Warnings = warnings };
        yield return new SpeechResponseMetadataPart { ModelId = model, Timestamp = DateTime.UtcNow };
        await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { type = "Speak", text = request.Input }).AsMemory(), WebSocketMessageType.Text, true, token);
        await socket.SendAsync("{\"type\":\"Flush\"}"u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, token);

        var events = new List<JsonElement>();
        var gotAudio = false;
        while (await ReadSpeechMessageAsync(socket, token) is { } frame)
        {
            if (frame.MessageType == WebSocketMessageType.Binary)
            {
                if (frame.Payload.Length > 0)
                {
                    gotAudio = true;
                    if (includeRaw) yield return new SpeechRawPart { RawValue = Convert.ToBase64String(frame.Payload) };
                    yield return new SpeechAudioPart { Audio = Convert.ToBase64String(frame.Payload),
                        AudioFormat = new() { Type = mime, Rate = sampleRate ?? defaultRate } };
                }
                continue;
            }

            var item = JsonSerializer.Deserialize<JsonElement>(frame.Payload);
            if (includeRaw) yield return new SpeechRawPart { RawValue = item };
            if (item.ValueKind != JsonValueKind.Object) throw new IOException("Deepgram speech stream returned an invalid event.");
            events.Add(item);
            switch (String(item, "type"))
            {
                case "Metadata":
                    yield return new SpeechResponseMetadataPart { ModelId = model, Timestamp = DateTime.UtcNow, Body = item };
                    break;
                case "Warning": break;
                case "Error":
                    throw new IOException("Deepgram speech stream failed: " + (String(item, "description") ?? String(item, "message") ?? "unknown error"));
                case "Flushed":
                    if (!gotAudio) throw new IOException("Deepgram completed speech without audio.");
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, token);
                    yield return new SpeechFinishPart { ProviderMetadata = NativeMediaOptions.Metadata(Id, new { events }) };
                    yield break;
            }
        }

        throw new IOException("Deepgram speech stream ended without completion.");
    }

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName, string? language,
        IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var nativeOptions = NativeMediaOptions.Read(Id, options, TranscriptionReserved);
        var query = TranscriptionOptions(nativeOptions);
        query["model"] = model;
        if (!string.IsNullOrWhiteSpace(language)) query["language"] = language;
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var body = new StreamContent(audio);
        body.Headers.ContentType = MediaTypeHeaderValue.TryParse(mediaType, out var type) ? type : new("application/octet-stream");
        var root = await JsonAsync<JsonElement>(client, HttpMethod.Post, ListenPath(model) + "?" + TranscriptionQuery(query, nativeOptions), body, "Token", key, headers, ct);
        var channels = Array(Property(Property(root, "results"), "channels")).ToArray();
        if (channels.Length == 0) throw new JsonException("Deepgram returned no transcript channel.");
        var alternatives = channels.Select(c => Array(Property(c, "alternatives")).FirstOrDefault()).ToArray();
        var segments = alternatives.SelectMany(a => Array(Property(a, "words"))).Select(w => new TranscriptionSegment
        { Text = String(w, "punctuated_word") ?? String(w, "word") ?? "", StartSecond = Number(w, "start") ?? 0, EndSecond = Number(w, "end") ?? 0 });
        return new() { Text = string.Join(' ', alternatives.Select(a => String(a, "transcript"))), Language = String(channels[0], "detected_language") ?? language,
            DurationInSeconds = Number(Property(root, "metadata"), "duration"), Segments = segments.ToArray(),
            ProviderMetadata = NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeResult(root, key)) };
    }

    public async IAsyncEnumerable<StreamingTranscriptionPart> StreamTranscriptionAsync(StreamingTranscriptionRequest request,
        IReadOnlyDictionary<string, string> headers, [EnumeratorCancellation] CancellationToken ct)
    {
        byte[] audio;
        try { audio = Convert.FromBase64String(request.Audio); }
        catch (FormatException) { throw new ProviderRequestException("Invalid base64 audio."); }
        if (audio.Length is 0 or > 25 * 1024 * 1024) throw new ProviderRequestException("Invalid audio length.", 413);
        var options = NativeMediaOptions.ReadScoped(Id, request.ProviderOptions, TranscriptionReserved);
        var query = TranscriptionOptions(options);
        query["model"] = request.Model;
        query["interim_results"] = "true";
        if (request.InputAudioFormat.Type is "pcm" or "pcm16" or "linear16" or "mulaw" or "alaw")
        {
            query["encoding"] = request.InputAudioFormat.Type is "pcm" or "pcm16" ? "linear16" : request.InputAudioFormat.Type;
            if (request.InputAudioFormat.Rate is not (>= 8000 and <= 96000)) throw new ProviderRequestException("Raw audio requires a valid sample rate.");
            query["sample_rate"] = request.InputAudioFormat.Rate.Value.ToString(CultureInfo.InvariantCulture);
        }
        var key = RequiredKey(credentials, Id);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        var socketCt = timeout.Token;
        using var client = clients.CreateClient(Id);
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Token " + key);
        var url = new UriBuilder(client.BaseAddress!) { Scheme = "wss", Path = "/" + ListenPath(request.Model), Query = TranscriptionQuery(query, options) };
        await socket.ConnectAsync(url.Uri, client, socketCt);
        var send = SendAudioAsync(socket, audio, timeout);
        try
        {
            yield return new TranscriptionStreamStartPart();
            yield return new TranscriptionResponseMetadataPart { Timestamp = DateTime.UtcNow, ModelId = request.Model };
            var segments = new List<TranscriptionSegment>();
            double? duration = null;
            var gotMetadata = false;
            Dictionary<string, JsonElement>? metadata = null;
            while (await ReadMessageAsync(socket, socketCt) is { } root)
            {
                if (request.IncludeRawChunks == true) yield return new TranscriptionRawPart { RawValue = root };
                switch (String(root, "type"))
                {
                    case "Metadata":
                        gotMetadata = true;
                        duration = Number(root, "duration");
                        metadata = NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeResult(root, key));
                        break;
                    case "Error": throw new IOException("Deepgram returned a transcription stream error.");
                    case "Results":
                        var first = Array(Property(Property(root, "channel"), "alternatives")).FirstOrDefault();
                        if (String(first, "transcript") is not { Length: > 0 } text) break;
                        var start = Number(root, "start") ?? 0;
                        var length = Number(root, "duration") ?? 0;
                        if (Property(root, "is_final").ValueKind == JsonValueKind.True)
                        {
                            segments.Add(new() { Text = text, StartSecond = start, EndSecond = start + length });
                            yield return new TranscriptionFinalPart { Text = text, StartSecond = start, EndSecond = start + length,
                                ProviderMetadata = NativeMediaOptions.Metadata(Id, NativeMediaOptions.SafeResult(root, key)) };
                        }
                        else yield return new TranscriptionPartialPart { Text = text, StartSecond = start, DurationInSeconds = length };
                        break;
                }
            }
            await send;
            if (!gotMetadata) throw new IOException("Deepgram did not send terminal transcription metadata.");
            yield return new TranscriptionFinishPart { Text = string.Join(' ', segments.Select(s => s.Text)), Segments = segments,
                DurationInSeconds = duration, ProviderMetadata = metadata };
        }
        finally
        {
            await timeout.CancelAsync();
            try { await send; } catch (Exception e) when (e is WebSocketException or OperationCanceledException or IOException) { }
        }
    }

    public async Task<RealtimeTokenResponse> CreateRealtimeTokenAsync(string model, RealtimeTokenRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var settings = ProviderOptions(request.SessionConfig?.ProviderOptions);
        var ttl = 30;
        if (settings?.TryGetValue("ttl_seconds", out var value) == true && (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out ttl) || ttl is < 1 or > 3600))
            throw new ProviderRequestException("Deepgram ttl_seconds must be an integer from 1 to 3600.");
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        var response = await JsonAsync<JsonElement>(client, HttpMethod.Post, "v1/auth/grant", JsonContent.Create(new { ttl_seconds = ttl }), "Token", key, headers, ct);
        var path = model == RealtimeSpeechModel ? "/v1/speak" : "/" + ListenPath(model);
        var url = new UriBuilder(client.BaseAddress!) { Scheme = "wss", Path = path, Query = "model=" + Uri.EscapeDataString(model) };
        return new() { Token = RealtimeOptions.Required(response, "access_token", key), Url = url.Uri.AbsoluteUri,
            ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(Number(response, "expires_in") ?? ttl).ToUnixTimeSeconds() };
    }

    private static async Task SendAudioAsync(ClientWebSocket socket, byte[] audio, CancellationTokenSource timeout)
    {
        try
        {
            for (var offset = 0; offset < audio.Length; offset += 8192)
                await socket.SendAsync(audio.AsMemory(offset, Math.Min(audio.Length - offset, 8192)), WebSocketMessageType.Binary, true, timeout.Token);
            await socket.SendAsync("{\"type\":\"CloseStream\"}"u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, timeout.Token);
        }
        catch { await timeout.CancelAsync(); throw; }
    }

    private static async Task<JsonElement?> ReadMessageAsync(ClientWebSocket socket, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var bytes = new byte[4096];
        while (true)
        {
            var result = await socket.ReceiveAsync(bytes.AsMemory(), ct);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            if (result.MessageType != WebSocketMessageType.Text || buffer.Length + result.Count > 1024 * 1024)
                throw new IOException("Unexpected Deepgram message.");
            buffer.Write(bytes, 0, result.Count);
            if (result.EndOfMessage) return JsonSerializer.Deserialize<JsonElement>(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
        }
    }

    private static double? Number(JsonElement root, string name) => Property(root, name) is { ValueKind: JsonValueKind.Number } n ? n.GetDouble() : null;
    private static IReadOnlyDictionary<string, JsonElement>? ProviderOptions(Dictionary<string, JsonElement>? options)
        => options?.TryGetValue(Id, out var selected) == true && selected.ValueKind == JsonValueKind.Object
            ? selected.EnumerateObject().ToDictionary(x => x.Name, x => x.Value) : null;

    private static Dictionary<string, string> Options(IReadOnlyDictionary<string, JsonElement>? values, string[] allowed)
        => values?.Where(x => allowed.Contains(x.Key, StringComparer.Ordinal) && x.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
            .ToDictionary(x => x.Key, x => x.Value.ValueKind == JsonValueKind.String ? x.Value.GetString()! : x.Value.GetRawText()) ?? new();

    private static string Query(Dictionary<string, string> values) => string.Join('&', values.Select(x => $"{Uri.EscapeDataString(x.Key)}={Uri.EscapeDataString(x.Value)}"));
    private static string ListenPath(string model)
        => model.StartsWith("flux-general-", StringComparison.OrdinalIgnoreCase) ? "v2/listen" : "v1/listen";
    private static readonly IReadOnlySet<string> NoReservedOptions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    private static Dictionary<string, JsonElement> ThinkPayload(ChatCompletionOptions request, bool stream)
    {
        var body = JsonSerializer.SerializeToElement(request, Json);
        var payload = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["model"] = JsonSerializer.SerializeToElement(request.Model, Json),
            ["messages"] = JsonSerializer.SerializeToElement(ThinkMessages(body), Json),
            ["stream"] = JsonSerializer.SerializeToElement(stream, Json)
        };
        if (Property(body, "temperature") is { ValueKind: JsonValueKind.Number } temperature) payload["temperature"] = temperature;
        if (Property(body, "tools") is { ValueKind: JsonValueKind.Array } tools && tools.GetArrayLength() > 0) payload["tools"] = ValidateTools(tools);
        if (Property(body, "reasoning_effort") is { ValueKind: JsonValueKind.String } effort) payload["reasoning_effort"] = effort;
        if (Property(body, "tool_choice").ValueKind != JsonValueKind.Undefined)
            throw new ProviderRequestException("Deepgram /v1/think does not support tool_choice. Use tools only.", 422);
        foreach (var unsupported in new[]
                 { "max_tokens", "max_completion_tokens", "top_p", "stop", "n", "seed", "response_format", "frequency_penalty", "presence_penalty", "logprobs", "user", "store" })
            if (Property(body, unsupported).ValueKind != JsonValueKind.Undefined)
                throw new ProviderRequestException($"Deepgram /v1/think does not support {unsupported}.", 422);

        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        if (TakeOption(options, out var reasoning, "reasoning_effort", "reasoningEffort"))
        {
            if (reasoning.ValueKind != JsonValueKind.String) throw new ProviderRequestException("Deepgram reasoning_effort must be a string.", 422);
            payload["reasoning_effort"] = reasoning;
        }
        if (TakeOption(options, out var mipOptOut, "mip_opt_out", "mipOptOut"))
        {
            if (mipOptOut.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new ProviderRequestException("Deepgram mip_opt_out must be a boolean.", 422);
            payload["mip_opt_out"] = mipOptOut;
        }
        if (TakeOption(options, out var streamOptions, "stream_options", "streamOptions"))
        {
            if (!stream) throw new ProviderRequestException("Deepgram stream_options is only valid when stream=true.", 422);
            if (streamOptions.ValueKind != JsonValueKind.Object || Property(streamOptions, "include_usage").ValueKind != JsonValueKind.True
                || streamOptions.EnumerateObject().Any(item => item.Name != "include_usage"))
                throw new ProviderRequestException("Deepgram stream_options must be exactly {\"include_usage\":true}.", 422);
        }
        if (TakeOption(options, out var model, "model") && (model.ValueKind != JsonValueKind.String || model.GetString() != request.Model))
            throw new ProviderRequestException("Deepgram model overrides must match request.model.", 422);
        if (TakeOption(options, out _, "messages", "tools", "stream"))
            throw new ProviderRequestException("Deepgram native options cannot override model, messages, tools, or stream.", 422);
        if (options.Count > 0)
            throw new ProviderRequestException($"Unsupported Deepgram /v1/think options: {string.Join(", ", options.Keys.OrderBy(x => x))}.", 422);

        if (stream) payload["stream_options"] = JsonSerializer.SerializeToElement(new { include_usage = true }, Json);
        return payload;
    }

    private static object[] ThinkMessages(JsonElement body)
    {
        var messages = Array(Property(body, "messages")).ToArray();
        if (messages.Length == 0) throw new ProviderRequestException("Deepgram /v1/think requires at least one message.", 422);
        return messages.Select(MapMessage).ToArray();
    }

    private static object MapMessage(JsonElement message)
    {
        var role = String(message, "role");
        if (role is not ("system" or "developer" or "user" or "assistant" or "tool"))
            throw new ProviderRequestException("Deepgram /v1/think supports system, developer, user, assistant, and tool roles.", 422);
        var content = Property(message, "content");
        var toolCalls = Property(message, "tool_calls");
        return role switch
        {
            "assistant" when toolCalls.ValueKind == JsonValueKind.Array && toolCalls.GetArrayLength() > 0
                => new
                {
                    role,
                    content = content.ValueKind is JsonValueKind.String ? content.GetString() : content.ValueKind == JsonValueKind.Null ? null
                        : throw new ProviderRequestException("Deepgram assistant content must be a string or null when tool_calls are present.", 422),
                    tool_calls = ValidateToolCalls(toolCalls)
                },
            "tool" when content.ValueKind == JsonValueKind.String && String(message, "tool_call_id") is { Length: > 0 } id
                => new { role, content = content.GetString()!, tool_call_id = id, name = String(message, "name") },
            _ when content.ValueKind == JsonValueKind.String => new { role, content = content.GetString()! },
            _ => throw new ProviderRequestException("Deepgram /v1/think only accepts string message content.", 422)
        };
    }

    private static object[] ValidateToolCalls(JsonElement toolCalls)
        => Array(toolCalls).Select(call =>
        {
            if (String(call, "type") != "function") throw new ProviderRequestException("Deepgram tool_calls support function type only.", 422);
            if (String(call, "id") is not { Length: > 0 } id) throw new ProviderRequestException("Deepgram tool_calls require an id.", 422);
            if (Property(call, "function") is not { ValueKind: JsonValueKind.Object } function) throw new ProviderRequestException("Deepgram tool_calls require a function object.", 422);
            if (String(function, "name") is not { Length: > 0 } name) throw new ProviderRequestException("Deepgram tool_calls.function.name is required.", 422);
            if (String(function, "arguments") is not { } arguments) throw new ProviderRequestException("Deepgram tool_calls.function.arguments is required.", 422);
            return new { id, type = "function", function = new { name, arguments } };
        }).ToArray();

    private static JsonElement ValidateTools(JsonElement tools)
        => JsonSerializer.SerializeToElement(Array(tools).Select(tool =>
        {
            if (String(tool, "type") != "function") throw new ProviderRequestException("Deepgram tools support function type only.", 422);
            if (Property(tool, "function") is not { ValueKind: JsonValueKind.Object } function) throw new ProviderRequestException("Deepgram tools require a function object.", 422);
            if (String(function, "name") is not { Length: > 0 } name) throw new ProviderRequestException("Deepgram function tool name is required.", 422);
            if (String(function, "description") is not { Length: > 0 } description) throw new ProviderRequestException("Deepgram function tool description is required.", 422);
            if (Property(function, "parameters") is not { ValueKind: JsonValueKind.Object } parameters)
                throw new ProviderRequestException("Deepgram function tool parameters must be an object.", 422);
            return new { type = "function", function = new { name, description, parameters = Copy(parameters) } };
        }).ToArray(), Json);

    private static bool TakeOption(Dictionary<string, JsonElement> options, out JsonElement value, params string[] aliases)
    {
        foreach (var alias in aliases)
            foreach (var name in options.Keys.Where(name => name.Equals(alias, StringComparison.OrdinalIgnoreCase)).ToArray())
                if (options.Remove(name, out value)) return true;
        value = default;
        return false;
    }

    private static Dictionary<string, string> TranscriptionOptions(IReadOnlyDictionary<string, JsonElement> options)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in options)
        {
            if (name is "prompt" or "temperature" or "timestamp_granularities" or "timestamp_granularities[]")
                throw new ProviderRequestException("Deepgram does not support OpenAI prompt, temperature or timestamp granularity options.", 422);
            if (name.Equals("callback", StringComparison.OrdinalIgnoreCase) || name.Equals("callback_method", StringComparison.OrdinalIgnoreCase))
                throw new ProviderRequestException("Deepgram callbacks are not supported for transcription.", 422);
            if (value.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
                values[name] = value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();
            else if (value.ValueKind is not (JsonValueKind.Array or JsonValueKind.Null or JsonValueKind.Undefined))
                throw new ProviderRequestException($"Deepgram transcription option '{name}' must be a scalar or an array of strings.");
        }
        return values;
    }

    private static string TranscriptionQuery(Dictionary<string, string> values, IReadOnlyDictionary<string, JsonElement> options)
    {
        var query = Query(values);
        foreach (var (name, value) in options)
        {
            if (value.ValueKind != JsonValueKind.Array || values.ContainsKey(name)) continue;
            foreach (var item in value.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                    throw new ProviderRequestException($"Deepgram {name} entries must be strings.");
                query += "&" + Uri.EscapeDataString(name) + "=" + Uri.EscapeDataString(item.GetString()!);
            }
        }
        return query;
    }

    private static async IAsyncEnumerable<StreamingSpeechPart> ReadBufferedSpeechAsync(HttpResponseMessage response, string model, bool includeRaw,
        [EnumeratorCancellation] CancellationToken ct)
    {
        yield return new SpeechStreamStartPart();
        yield return new SpeechResponseMetadataPart { ModelId = model, Timestamp = DateTime.UtcNow,
            Headers = NativeHttp.SafeResponseMetadataHeaders(response) };
        var mime = response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var chunk = new byte[16 * 1024];
        var gotAudio = false;
        while (await stream.ReadAsync(chunk, ct) is > 0 and var count)
        {
            gotAudio = true;
            var encoded = Convert.ToBase64String(chunk, 0, count);
            if (includeRaw) yield return new SpeechRawPart { RawValue = encoded };
            yield return new SpeechAudioPart { Audio = encoded, AudioFormat = new() { Type = mime } };
        }
        if (!gotAudio) throw new IOException("Deepgram returned empty speech audio.");
        if (response is SpeechProviderResponse speech && speech.ProviderMetadata is { } metadata)
            yield return new SpeechFinishPart { ProviderMetadata = metadata };
        else yield return new SpeechFinishPart();
    }

    private static (string Encoding, string? Container, string Mime, int? DefaultRate) ParseSpeechFormat(string? responseFormat)
    {
        var format = responseFormat?.Trim().ToLowerInvariant();
        return format switch
        {
            null or "" or "mp3" or "audio/mpeg" or "audio/mp3" => ("mp3", null, "audio/mpeg", null),
            "opus" or "audio/opus" or "audio/ogg" or "ogg" => ("opus", "ogg", "audio/ogg", 48000),
            "wav" or "wave" or "audio/wav" or "audio/x-wav" => ("linear16", "wav", "audio/wav", null),
            "pcm" or "pcm16" or "audio/pcm" or "audio/l16" => ("linear16", "none", "application/octet-stream", null),
            "flac" or "audio/flac" => ("flac", null, "audio/flac", null),
            _ => throw new ProviderRequestException("Unsupported Deepgram audio format.", 422)
        };
    }

    private static async Task<(WebSocketMessageType MessageType, byte[] Payload)?> ReadSpeechMessageAsync(ClientWebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        WebSocketMessageType? type = null;
        while (true)
        {
            var packet = await socket.ReceiveAsync(buffer.AsMemory(), ct);
            if (packet.MessageType == WebSocketMessageType.Close) return null;
            if (packet.MessageType is not (WebSocketMessageType.Text or WebSocketMessageType.Binary))
                throw new IOException("Deepgram speech stream returned an invalid frame.");
            if (type is null) type = packet.MessageType;
            else if (type != packet.MessageType) throw new IOException("Deepgram speech stream changed frame type mid-message.");
            if (message.Length + packet.Count > 8 * 1024 * 1024) throw new IOException("Deepgram speech stream message exceeded size limits.");
            message.Write(buffer, 0, packet.Count);
            if (!packet.EndOfMessage) continue;
            return (type.Value, message.ToArray());
        }
    }
}
