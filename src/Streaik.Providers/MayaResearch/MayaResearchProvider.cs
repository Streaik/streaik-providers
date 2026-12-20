using System.Globalization;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.MayaResearch;

public static class MayaResearchRegistration
{
    public static IServiceCollection AddMayaResearch(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, MayaResearchProvider.Id, "https://tts.mayaresearch.ai/");
        return services.AddProvider<MayaResearchProvider>(MayaResearchProvider.Id);
    }
}

internal sealed class MayaResearchProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IStreamingSpeechProvider, IChatAudioRoutingProvider
{
    internal const string Id = "mayaresearch", Calyx = "maya-calyx";
    // The full roster in Maya's HTTP API reference; the cookbook snapshot is deliberately narrower.
    private static readonly string[] Voices = ["Aarav", "Amit", "Arushi", "Diya", "Gargi", "Kabir", "Kavita", "Tarini", "Vikram", "Nila", "Neeraj", "Neha",
        "Rahul", "Rehan", "Riya", "Rohan", "Tripti", "Zara", "Sagar", "SagarM", "Samar", "Sana", "Seema", "Shailika", "Shreeraj", "Vikas"];
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase) { "model", "text", "input", "stream", "stream_format", "response_format" };

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { Length: > 0 }) yield break;
        yield return new() { Id = Calyx, Name = "Maya Calyx", Type = "speech", OwnedBy = "MayaResearch" };
        foreach (var voice in Voices)
        {
            ct.ThrowIfCancellationRequested();
            yield return new() { Id = $"{Calyx}/{voice}", Name = $"Maya Calyx · {voice}", Type = "speech", OwnedBy = "MayaResearch", Tags = ["voice"] };
        }
    }

    public bool IsSpeechModel(string model) => model == Calyx || model.StartsWith(Calyx + "/", StringComparison.Ordinal) && model[(Calyx.Length + 1)..] is { Length: > 0 } voice && !voice.Contains('/');
    public bool IsTranscriptionModel(string model) => false;

    public Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, false, headers, ct);

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, true, headers, ct);

    private async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, bool streaming, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (!IsSpeechModel(request.Model)) throw new ProviderRequestException("Select Maya Calyx.", 422);
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ProviderRequestException("Maya requires nonempty text.");
        var fields = Read(Id, request.AdditionalProperties, Reserved, legacyMetadata: true);
        if (request.Model != Calyx) Set(fields, "voice", request.Model[(Calyx.Length + 1)..]);
        else if (!string.IsNullOrWhiteSpace(request.Voice)) fields.TryAdd("voice", JsonSerializer.SerializeToElement(request.Voice));
        if (!fields.TryGetValue("voice", out var voice) || voice.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(voice.GetString()))
            throw new ProviderRequestException("Maya Calyx requires a case-sensitive voice ID.", 422);
        var output = request.ResponseFormat?.ToLowerInvariant();
        var wrap = output is "wav" or "wave" || output is null && !streaming && !fields.ContainsKey("encoding");
        var mapped = output switch
        {
            null or "wav" or "wave" => null, "pcm" or "pcm16" or "pcm_s16le" => "pcm_s16le", "mulaw" or "ulaw" or "pcmu" => "mulaw",
            _ => throw new ProviderRequestException("Maya supports PCM, µ-law or WAV wrapping.", 422)
        };
        if (mapped is not null) fields.TryAdd("encoding", JsonSerializer.SerializeToElement(mapped));
        if (fields.TryGetValue("sample_rate", out var sampleRate) && (sampleRate.ValueKind != JsonValueKind.Number
            || !sampleRate.TryGetInt32(out var hz) || hz is not (8000 or 16000 or 24000)))
            throw new ProviderRequestException("Maya sample_rate must be 8000, 16000 or 24000.", 422);
        if (fields.TryGetValue("encoding", out var encoding) && (encoding.ValueKind != JsonValueKind.String
            || encoding.GetString()?.ToLowerInvariant() is not ("pcm_s16le" or "mulaw")))
            throw new ProviderRequestException("Maya encoding must be pcm_s16le or mulaw.", 422);
        Set(fields, "model", "Maya Calyx");
        Set(fields, "text", request.Input);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var outbound = new HttpRequestMessage(HttpMethod.Post, "v1/tts") { Content = JsonContent.Create(fields) };
        outbound.Headers.Authorization = new("Bearer", key);
        outbound.Headers.UserAgent.ParseAdd("Streaik/1.0");
        NativeHttp.ApplyHeaders(outbound, headers);
        using var response = await NativeHttp.SendAsync(client, outbound, ct);
        var type = response.Content.Headers.ContentType;
        var codec = type?.MediaType?.ToLowerInvariant() switch { "audio/l16" => "pcm_s16le", "audio/basic" => "mulaw", _ => null };
        if (codec is null || !int.TryParse(type!.Parameters.FirstOrDefault(parameter => parameter.Name.Equals("rate", StringComparison.OrdinalIgnoreCase))?.Value?.Trim('"'),
            NumberStyles.None, CultureInfo.InvariantCulture, out var rate) || rate is not (8000 or 16000 or 24000)
            || response.Content.Headers.ContentLength == 0)
            throw new IOException("Maya returned no audio or an unsupported audio encoding or rate.");
        var metadata = HttpSpeechAudio.Headers(response, key);
        var replacement = wrap ? await HttpSpeechAudio.WaveAsync(response.Content, rate, codec, ct) : null;
        return HttpSpeechAudio.Take(response, Id, metadata, wrap ? "wav" : codec == "mulaw" ? "mulaw" : "pcm", rate, codec, replacement);
    }
}
