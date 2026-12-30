using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class S2SpeechRegistration
{
    public static IServiceCollection AddS2Speech(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, S2SpeechProvider.Id, "https://s2speech.com/v1/");
        return services.AddProvider<S2SpeechProvider>(S2SpeechProvider.Id);
    }
}

internal sealed class S2SpeechProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), ITranscriptionProvider, IChatAudioRoutingProvider, INativeChatOptionsProvider
{
    internal const string Id = "s2speech";
    public bool UsesScopedChatOptions => true;
    protected override bool AcceptChatOptionEnvelopes => true;
    public override IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct) => StaticModelListing.ListAsync(Id, ConfiguredApiKey(), ct);
    public bool IsSpeechModel(string model) => false;
    public bool IsTranscriptionModel(string model) => model == "transcribe";

    public async Task<TranscriptionResponse> TranscribeAsync(string model, Stream audio, string mediaType, string fileName,
        string? language, IReadOnlyDictionary<string, JsonElement>? options, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsTranscriptionModel(model)) throw new ProviderRequestException("Unknown S2Speech transcription model.");
        var fields = MediaJobs.FileOptions(Id, audio, options, "timestamps");
        var timestamps = true;
        if (fields.TryGetValue("timestamps", out var requested) && !bool.TryParse(requested.ToString(), out timestamps))
            throw new ProviderRequestException("timestamps must be a boolean.");
        // The API selects the recognizer. The local routing alias is not an upstream model.
        using var form = new MultipartFormDataContent();
        AddFile(form, "file", audio, mediaType, fileName);
        var hint = string.IsNullOrWhiteSpace(language) ? NativeMediaOptions.StringOption(fields, "language") ?? "vi" : language;
        form.Add(new StringContent(hint), "language");
        form.Add(new StringContent(timestamps ? "true" : "false"), "timestamps");
        var key = ApiKey();
        using var client = CreateClient();
        var raw = await JsonAsync<JsonElement>(client, HttpMethod.Post, "transcribe", form, "Bearer", key, headers, ct);
        var body = NativeMediaOptions.SafeResult(raw, key);
        return MediaJobs.Transcript(Id, body, body, NativeUsage(body) ?? UsageCounts(body, "duration"));
    }
}
