using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers;

public static class BodhanAIRegistration
{
    public static IServiceCollection AddBodhanAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, BodhanAIProvider.Id, "https://api.bodhan.ai/v1/");
        return services.AddProvider<BodhanAIProvider>(BodhanAIProvider.Id);
    }
}

internal sealed class BodhanAIProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : TranslationSpeechProvider(clients, credentials, Id, "indic-speak", "indic-transcribe", Speakers, true)
{
    internal const string Id = "bodhanai";
    private static readonly string[] Speakers = ("Prastuti Ankur Ishita Sourav Gwrbw Sansuma Preeti Sham Dhara Parth Kavya Suhani Amit " +
        "Deepika Adarsh Anjali Sandeep Zoon Ishfaq Vaidehi Madhukar Lakshmi Kiran Thoibi Chaoba Anagha Chinmay Srijana Sagar " +
        "Itishree Akash Kaur Manpreet Bharati Aryaman Phulmani Sibu Moomal Rano Anitha Arun Sravani Vamsi Saba Zaid").Split(' ');

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
        await foreach (var model in StaticModelListing.ListAsync(Id, ConfiguredApiKey(), ct))
        {
            if (model.Id == "indic-translate") model.Tags = ["translate"];
            yield return model;
        }
        foreach (var voice in Voices()) yield return voice;
    }

    protected override object SpeechBody(AudioSpeechRequest request, string? voice)
    {
        var options = Options(Id, request.AdditionalProperties, "lang", "language", "style", "instructions");
        var instructions = request.Instructions ?? StringOption(options, "instructions");
        if (string.IsNullOrWhiteSpace(voice)) throw new ProviderRequestException("Bodhan requires a voice.");
        if (instructions == null)
        {
            var lang = StringOption(options, "lang") ?? StringOption(options, "language") ?? throw new ProviderRequestException("Bodhan requires a speech language.");
            instructions = JsonSerializer.Serialize(new { lang, style = StringOption(options, "style") }, Json);
        }
        return new { model = "indic-speak", input = request.Input, voice, instructions };
    }

    protected override bool IsTask(ChatCompletionOptions request) => true;
    protected override async Task<ChatCompletion> RunAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var key = ApiKey();
        using var client = CreateClient();
        if (request.Model == "indic-ocr")
        {
            var page = Page(request, false);
            var fields = Options(Id, request.AdditionalProperties, "table_format", "max_tokens");
            Set(fields, "model", request.Model);
            Set(fields, "messages", new[] { new { role = "user", content = new[] { new { type = "image_url", image_url = new { url = page.Url } } } } });
            if (request.MaxTokens is { } limit) Set(fields, "max_tokens", limit);
            var raw = SafeResult(await NativeHttp.PostAsync<object, JsonElement>(client, "chat/completions", fields, Bearer(key), headers, Json, ct), key);
            var result = raw.Deserialize<ChatCompletion>(Json) ?? throw new JsonException("Missing OCR result.");
            (result.AdditionalProperties ??= new())["providerMetadata"] = NativeTextTask.Metadata(Id, raw)["providerMetadata"];
            return result;
        }
        var translate = request.Model switch
        {
            "indic-translate" => true, "indic-transliterate" => false,
            _ => throw new ProviderRequestException("Select a Bodhan language model.", 422)
        };
        var language = translate ? "target_language" : "language";
        var body = Options(Id, request.AdditionalProperties, language, "script", "max_output_tokens");
        var code = StringOption(body, language) ?? throw new ProviderRequestException($"Bodhan requires {language}.");
        var script = StringOption(body, "script");
        if (code is "bhb" or "bho" || !translate && (code == "en" || script == "codemix") || code == "en" && script == "roman"
            || script == "codemix" && code is "en" or "ks-Deva" or "sd-Arab") throw new ProviderRequestException("Unsupported language and script combination.");
        var user = request.Messages.LastOrDefault(m => m.Role == "user") ?? throw new ProviderRequestException("Bodhan requires text.");
        Set(body, "text", NativeTextTask.Text(user.Content));
        if (request.MaxTokens is { } max) body.TryAdd("max_output_tokens", JsonSerializer.SerializeToElement(max));
        var (response, upstream) = await NativeHttp.PostJsonAsync(client, translate ? "/translate" : "/transliterate", body, Bearer(key), headers, Json, ct);
        response = SafeResult(response, key);
        var text = String(response, translate ? "translation" : "transliteration") ?? throw new JsonException("Missing Bodhan result.");
        var metadata = ToObject(response);
        if (upstream.TryGetValue("x-request-id", out var correlation)) metadata["request_id"] = correlation;
        var completion = NativeTextTask.Result(request.Model, Id, text, metadata);
        if (Property(response, "usage") is { ValueKind: JsonValueKind.Object } usage) completion.Usage = usage.Deserialize<ChatCompletionUsage>(Json);
        if (Property(response, "truncated").ValueKind == JsonValueKind.True) completion.Choices.Single().FinishReason = "length";
        return completion;
    }
}
