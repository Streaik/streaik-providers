using System.Runtime.CompilerServices;
using System.Text.Json;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

// Native text completions have no Gateway route. Keep choices[].text and usage intact.
public sealed class EldrimCompletions
{
    private static readonly Dictionary<string, string> NoHeaders = [];
    private readonly EldrimProvider provider;
    private readonly IHttpClientFactory clients;
    private readonly IProviderCredentials credentials;

    internal EldrimCompletions(EldrimProvider provider, IHttpClientFactory clients, IProviderCredentials credentials)
        => (this.provider, this.clients, this.credentials) = (provider, clients, credentials);

    private async Task<Dictionary<string, JsonElement>> PayloadAsync(JsonElement request, bool stream, CancellationToken ct)
    {
        if (String(request, "model") is not { Length: > 0 } model || String(request, "prompt") is null)
            throw new ProviderRequestException("Eldrim completions require a model and one string prompt.");
        await provider.RequireAsync(model, "completions", ct);
        var body = request.EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
        NativeMediaOptions.Set(body, "stream", stream);
        return body;
    }

    public async Task<JsonElement> CompleteAsync(JsonElement request, CancellationToken ct = default)
    {
        using var client = clients.CreateClient(EldrimProvider.Id);
        return await NativeHttp.PostAsync<Dictionary<string, JsonElement>, JsonElement>(client, "completions", await PayloadAsync(request, false, ct),
            NativeHttp.Bearer(RequiredKey(credentials, EldrimProvider.Id)), NoHeaders, Json, ct, errorCode: EldrimProvider.Code);
    }

    public async IAsyncEnumerable<JsonElement> StreamAsync(JsonElement request, [EnumeratorCancellation] CancellationToken ct = default)
    {
        using var client = clients.CreateClient(EldrimProvider.Id);
        await foreach (var frame in NativeHttp.StreamAsync<Dictionary<string, JsonElement>, JsonElement>(client, "completions",
            await PayloadAsync(request, true, ct), NativeHttp.Bearer(RequiredKey(credentials, EldrimProvider.Id)), NoHeaders, Json,
            part => part.TryGetProperty("error", out _), ct, errorCode: EldrimProvider.Code)) yield return frame;
    }
}
