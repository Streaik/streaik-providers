using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class ShisaAIRegistration
{
    public static IServiceCollection AddShisaAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ShisaAIProvider.Id, "https://api.shisa.ai/");
        return services.AddProvider<ShisaAIProvider>(ShisaAIProvider.Id);
    }
}

internal sealed partial class ShisaAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id, "openai/v1/", Code), INativeChatOptionsProvider,
        IStreamingSpeechProvider, ITranscriptionProvider, IChatAudioRoutingProvider
{
    internal const string Id = "shisaai";
    private const string Translation = "shisa-ai/chotto", Speech = "tts", Asr = "asr";
    private static string? Code(JsonElement body) => String(Property(body, "error"), "code");
    protected override bool AcceptChatOptionEnvelopes => true;
    protected override string ReadModelType(JsonElement row) => "language";
    protected override int? ReadContextWindow(JsonElement row) => ProviderModelJson.ReadInt32(row, "max_model_len");

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        await foreach (var model in base.ListModelsAsync(ct))
            if (model.Id != Translation) yield return model;
        yield return new() { Id = Translation, Type = "language", OwnedBy = Id, Name = "Shisa Translation", Tags = ["translate"] };
        yield return new() { Id = Asr, Type = "transcription", OwnedBy = Id, Name = "Shisa ASR" };
        yield return new() { Id = Speech, Type = "speech", OwnedBy = Id, Name = "Shisa TTS" };
        using var client = CreateClient();
        JsonElement voices;
        try { voices = await NativeHttp.GetAsync<JsonElement>(client, "tts/voices", ChatAuth(), ct); }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Forbidden) { yield break; }
        foreach (var row in Array(Property(voices, "voices")))
        {
            if (String(row, "id") is not { } voice || !Guid.TryParseExact(voice, "D", out _)) continue;
            yield return new() { Id = $"{Speech}/{voice}", Type = "speech", OwnedBy = Id, Tags = ["voice"],
                Name = String(row, "description") ?? voice, Description = $"{String(row, "language")} · {String(row, "gender")} · {Property(row, "formats")} · {Property(row, "sample_rates")} Hz · streaming: {Property(row, "streaming")}" };
        }
    }

    public override async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (request.Model != Translation) return await base.CompleteChatAsync(request, headers, ct);
        using var client = CreateClient();
        using var form = TranslateForm(request, false);
        using var response = await SendAsync(client, HttpMethod.Post, "translate/", form, "Bearer", ApiKey(), headers, ct, Code);
        var result = await NativeHttp.ReadAsync<ChatCompletion>(response, Json, ct);
        result.Object = "chat.completion";
        return result;
    }

    public override async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (request.Model != Translation)
        {
            await foreach (var part in base.StreamChatAsync(request, headers, ct)) yield return part;
            yield break;
        }
        using var client = CreateClient();
        using var form = TranslateForm(request, true);
        using var response = await SendAsync(client, HttpMethod.Post, "translate/", form, "Bearer", ApiKey(), headers, ct, Code);
        ChatCompletionUpdate? last = null;
        await foreach (var part in NativeHttp.ReadSseAsync<ChatCompletionUpdate>(response, Json, _ => false, ct))
        {
            part.Object = "chat.completion.chunk";
            if (part.AdditionalProperties?.ContainsKey("error") == true) { yield return part; yield break; }
            last = part;
            yield return part;
        }
        if (last is null) throw new IOException("Empty translation stream.");
        yield return new() { Id = last.Id, Created = last.Created, Model = last.Model, Choices = [new() { Index = 0, FinishReason = "stop" }] };
    }

    private static MultipartFormDataContent TranslateForm(ChatCompletionOptions request, bool stream)
    {
        NativeTextTask.Validate(request);
        var user = request.Messages.LastOrDefault(m => m.Role == "user") ?? throw new ProviderRequestException("Text to translate is required.");
        var text = NativeTextTask.Text(user.Content);
        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, new HashSet<string>(), legacyMetadata: true);
        var source = NativeMediaOptions.StringOption(options, "source_lang");
        var target = NativeMediaOptions.StringOption(options, "target_lang");
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(target) || string.IsNullOrWhiteSpace(text))
            throw new ProviderRequestException("Shisa Translation requires text, source_lang and target_lang.");
        var form = new MultipartFormDataContent();
        form.Add(new StringContent(text), "text");
        form.Add(new StringContent(source), "source_lang");
        form.Add(new StringContent(target), "target_lang");
        form.Add(new StringContent(stream ? "true" : "false"), "stream");
        form.Add(new StringContent(NativeMediaOptions.StringOption(options, "model") ?? Translation), "model");
        if (NativeMediaOptions.StringOption(options, "context") is { } context) form.Add(new StringContent(context), "context");
        foreach (var word in Array(options.GetValueOrDefault("keywords"))) form.Add(new StringContent(word.ToString()), "keywords");
        return form;
    }
}
