using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Core.Models;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class ReadAloudAIProviderRegistration
{
    public static IServiceCollection AddReadAloudAI(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, ReadAloudAIProvider.Id, (_, client) =>
        {
            client.BaseAddress = new("https://api.readaloudai.org/");
            client.Timeout = TimeSpan.FromMinutes(3);
        });
        return services.AddProvider<ReadAloudAIProvider>(ReadAloudAIProvider.Id);
    }
}

internal sealed partial class ReadAloudAIProvider(IHttpClientFactory clients, IProviderCredentials credentials) : IModelListingProvider,
    IStreamingSpeechProvider, ITranscriptionProvider, INativeAudioTranscriptionProvider, IRealtimeTokenProvider, IChatAudioRoutingProvider
{
    internal const string Id = "readaloudai";
    private static readonly Regex SpeechModel = new(@"\A(live|studio)(?:/([A-Za-z0-9_-]{1,128}))?\z", RegexOptions.CultureInvariant);

    public bool IsSpeechModel(string model) => SpeechModel.IsMatch(model);
    public bool IsTranscriptionModel(string model) => model == "speech-to-text";

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var key = credentials.GetApiKey(Id);
        if (string.IsNullOrWhiteSpace(key)) yield break;
        await foreach (var model in StaticModelListing.ListAsync(Id, key, ct)) yield return model;
        using var client = clients.CreateClient(Id);
        using var request = new HttpRequestMessage(HttpMethod.Get, "v1/voices");
        request.Headers.Add("xi-api-key", key);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) yield break;
        var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in Array(Property(body, "voices")))
        {
            var voice = String(item, "voice_id");
            var tier = (String(item, "tier") ?? String(Property(item, "labels"), "tier"))?.ToLowerInvariant();
            if (voice is null || tier is not ("live" or "studio") || voice.StartsWith("clone-", StringComparison.Ordinal)) continue;
            var model = $"{tier}/{voice}";
            if (!SpeechModel.IsMatch(model) || !seen.Add(model)) continue;
            yield return new() { Id = model, Name = String(item, "name") ?? voice, Type = "speech", OwnedBy = "ReadAloudAI", Tags = ["voice", "realtime"],
                Description = String(item, "language") ?? String(Property(item, "labels"), "language") };
        }
    }

    public Task<HttpResponseMessage> SpeakStreamingAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => SpeakAsync(request, headers, ct);

    public async Task<HttpResponseMessage> SpeakAsync(AudioSpeechRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var model = SpeechModel.Match(request.Model);
        if (!model.Success) throw new ProviderRequestException("Select a ReadAloud speech model.", 422);
        var fields = NativeOptionsPayload.Build(request, Id, Json, mediaOptions: true);
        var native = NativeMediaOptions.Read(Id, request.AdditionalProperties, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        foreach (var name in new[] { "voice", "response_format", "speed" })
            if (native.TryGetValue(name, out var value)) fields.TryAdd(name, value);
        if (model.Groups[2].Success) NativeMediaOptions.Set(fields, "voice", model.Groups[2].Value);
        else if (!fields.TryGetValue("voice", out var voice) || voice.ValueKind == JsonValueKind.Null)
        {
            // The OpenAI-compatible endpoint uses the voice, not the model, to choose the engine.
            if (model.Groups[1].Value == "studio") throw new ProviderRequestException("Select a Studio voice for ReadAloud HTTP speech.", 422);
            NativeMediaOptions.Set(fields, "voice", "readaloud-default");
        }
        NativeMediaOptions.Set(fields, "model", model.Groups[1].Value);
        fields.Remove("stream_format");
        using var client = clients.CreateClient(Id);
        using var message = NativeHttp.Post("v1/audio/speech", fields, NativeHttp.Bearer(RequiredKey(credentials, Id)), headers, Json, "audio/*");
        return await NativeHttp.SendAsync(client, message, ct);
    }

    public async Task<RealtimeTokenResponse> CreateRealtimeTokenAsync(string model, RealtimeTokenRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var match = SpeechModel.Match(model);
        if (!match.Success) throw new ProviderRequestException("Select ReadAloud Live or Studio for realtime speech.");
        RealtimeOptions.ValidateNativeConfig(request.SessionConfig);
        if (RealtimeOptions.Read(request, Id).Count != 0) throw new ProviderRequestException("ReadAloud token provisioning takes no session options.");
        var key = RequiredKey(credentials, Id);
        var expiry = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 60; // Conservative: the lease starts before we send the request.
        using var client = clients.CreateClient(Id);
        using var message = new HttpRequestMessage(HttpMethod.Post, "tts/authorize")
        { Content = JsonContent.Create(new { key, engine = match.Groups[1].Value }, options: Json) };
        using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
        // Never replay authorization error bodies, which may contain secrets.
        if (!response.IsSuccessStatusCode) throw new ProviderRequestException("ReadAloud realtime authorization failed.",
            (int)response.StatusCode is >= 400 and <= 599 ? (int)response.StatusCode : 502);
        var body = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        if (String(body, "token") is not { Length: > 0 and <= 4096 } token || token.Contains(key, StringComparison.Ordinal)
            || token.StartsWith("rtts_", StringComparison.OrdinalIgnoreCase) || token.Any(c => c is < '!' or > '~')
            || String(body, "url") is not { Length: > 0 and <= 512 } value || value.Contains(key, StringComparison.Ordinal)
            || !Uri.TryCreate(value, UriKind.Absolute, out var url) || !Trusted(url, "wss") || url.AbsolutePath != "/tts"
            || url.Query.Length != 0 || !string.Equals(value, url.AbsoluteUri, StringComparison.Ordinal)
            || expiry <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            throw new ProviderRequestException("ReadAloud returned an invalid realtime credential.", 502);
        return new() { Token = token, Url = url.AbsoluteUri, ExpiresAt = expiry };
    }

    // The returned hostname is dynamic. Trust only ReadAloud's DNS namespace, not a shared hosting suffix.
    private static bool Trusted(Uri url, string scheme) => url.Scheme == scheme && url.IsDefaultPort && url.UserInfo.Length == 0
        && url.Fragment.Length == 0 && url.HostNameType == UriHostNameType.Dns
        && (url.IdnHost == "readaloudai.org" || url.IdnHost.EndsWith(".readaloudai.org", StringComparison.Ordinal));
}
