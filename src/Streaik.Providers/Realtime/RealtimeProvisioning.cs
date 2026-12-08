using System.Globalization;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Streaik.OpenAI.Models;
using Streaik.Vercel.Models;

namespace Streaik.Providers;

// Shared HTTP and wire helpers only. Each adapter decides how the credential is issued and used.
internal abstract class RealtimeProvisioning(IHttpClientFactory clients, IProviderCredentials credentials, string id)
    : IOpenAIRealtimeProvider
{
    protected sealed record Ticket(string Token, long? ExpiresAt, string? Url = null, JsonObject? Metadata = null);

    protected abstract Task<Ticket> ProvisionAsync(string model, JsonObject options, bool generic, CancellationToken ct);

    public async Task<JsonElement> CreateClientSecretAsync(JsonObject request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var session = request["session"] as JsonObject;
        var model = Text(session, "model") ?? throw new ProviderRequestException("A realtime model is required.");
        var options = ReadOptions(request["providerOptions"] ?? session?["providerOptions"]);
        var ticket = await ProvisionAsync(model, options, false, ct);
        var response = new JsonObject { ["value"] = ticket.Token, ["expires_at"] = ticket.ExpiresAt ?? 0 };
        if (ticket.Url is not null) response["url"] = ticket.Url;
        if (ticket.Metadata is not null) response["providerMetadata"] = new JsonObject { [id] = ticket.Metadata };
        return JsonSerializer.SerializeToElement(response);
    }

    public async Task<RealtimeTokenResponse> CreateRealtimeTokenAsync(string model, RealtimeTokenRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var config = request.SessionConfig;
        if (config is not null && (config.Instructions is not null || config.Voice is not null || config.OutputModalities is not null
            || config.InputAudioFormat is not null || config.OutputAudioFormat is not null || config.InputAudioTranscription is not null
            || config.OutputAudioTranscription is not null || config.HasTurnDetection || config.Tools is not null))
            throw new ProviderRequestException($"Use sessionConfig.providerOptions.{id} for native realtime options.");
        var options = config?.ProviderOptions?.TryGetValue(id, out var native) == true && native.ValueKind != JsonValueKind.Null
            ? MediaHttp.Copy(native) as JsonObject ?? throw new ProviderRequestException($"providerOptions.{id} must be an object.") : new();
        var ticket = await ProvisionAsync(model, options, true, ct);
        return new() { Token = ticket.Token, Url = ticket.Url ?? throw new JsonException("Missing realtime URL."), ExpiresAt = ticket.ExpiresAt };
    }

    protected string Key() => MediaHttp.RequiredKey(credentials, id).Trim();
    protected bool HasKey => !string.IsNullOrWhiteSpace(credentials.GetApiKey(id));

    protected async Task<JsonObject> SendAsync(HttpMethod method, string path, JsonObject? body, Action<HttpRequestMessage> auth,
        CancellationToken ct, params string[] secrets)
        => await SendJsonAsync(method, path, body, auth, ct, secrets) as JsonObject
            ?? throw new JsonException("Expected a realtime response object.");

    protected async Task<JsonNode> SendJsonAsync(HttpMethod method, string path, JsonObject? body, Action<HttpRequestMessage> auth,
        CancellationToken ct, params string[] secrets)
    {
        ct.ThrowIfCancellationRequested();
        using var client = clients.CreateClient(id);
        using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.Accept.ParseAdd("application/json");
        auth(request);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        // A successful upstream request may already have created a billable session. Do not retry by default.
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"{id} realtime provisioning failed (HTTP {(int)response.StatusCode}).", null, response.StatusCode);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var result = await JsonNode.ParseAsync(stream, cancellationToken: ct) ?? throw new JsonException("Missing realtime response.");
        CheckCredentials(result, secrets);
        return result;
    }

    protected Task<JsonObject> PostAsync(string path, JsonObject? body, CancellationToken ct, string scheme = "Bearer")
    {
        var key = Key();
        return SendAsync(HttpMethod.Post, path, body, req => req.Headers.Authorization = new(scheme, key), ct, key);
    }

    internal static void CheckCredentials(JsonNode? node, params string[] secrets)
    {
        if (node is JsonObject obj)
            foreach (var (name, value) in obj)
            {
                Check(name);
                CheckCredentials(value, secrets);
            }
        else if (node is JsonArray array)
            foreach (var item in array) CheckCredentials(item, secrets);
        else if (node is JsonValue scalar && scalar.TryGetValue<string>(out var text)) Check(text);

        void Check(string text)
        {
            if (secrets.Any(key => key.Length != 0 && (text == key || key.Length >= 8 && text.Contains(key, StringComparison.Ordinal))))
                throw new JsonException("Upstream realtime response contained a server credential.");
        }
    }

    protected static string? Text(JsonObject? obj, string name)
        => obj?[name] is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text : null;

    protected static string NeedText(JsonObject? obj, string name)
        => Text(obj, name) ?? throw new JsonException($"Missing realtime response field '{name}'.");

    protected static string Option(JsonObject obj, string name)
        => Text(obj, name) ?? throw new ProviderRequestException($"The realtime option '{name}' must be a nonempty string.");

    protected static string SecureUrl(string? value, bool allowHttps = false, string? domain = null)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == "wss" || allowHttps && uri.Scheme == "https")
            && uri.Port == 443 && uri.Host.Length > 0 && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0
            && (domain is null || uri.Host.Equals(domain, StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith('.' + domain, StringComparison.OrdinalIgnoreCase)))
            return value!;
        throw new JsonException("Upstream returned an invalid realtime connection URL.");
    }

    protected static long? Expiry(JsonNode? value)
    {
        if (value is not JsonValue scalar) return null;
        if (scalar.TryGetValue<long>(out var epoch) && epoch > 0) return epoch;
        return scalar.TryGetValue<string>(out var text)
            && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)
            ? time.ToUnixTimeSeconds() : null;
    }

    protected static long? Deadline(DateTimeOffset now, JsonNode? value)
        => value is JsonValue scalar && (scalar.TryGetValue<double>(out var seconds)
            || scalar.TryGetValue<string>(out var text) && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out seconds))
            && seconds > 0 && seconds < (DateTimeOffset.MaxValue - now).TotalSeconds ? now.AddSeconds(seconds).ToUnixTimeSeconds() : null;

    protected static JsonObject DecodeTicket(string value)
    {
        try
        {
            return JsonNode.Parse(new UTF8Encoding(false, true).GetString(Convert.FromBase64String(value))) as JsonObject
                ?? throw new JsonException("Invalid realtime ticket payload.");
        }
        catch (Exception ex) when (ex is FormatException or DecoderFallbackException)
        {
            throw new JsonException("Invalid realtime ticket encoding.");
        }
    }

    protected async IAsyncEnumerable<Model> Models(IEnumerable<(string Id, string Type)> models, [EnumeratorCancellation] CancellationToken ct)
    {
        if (!HasKey) yield break;
        await Task.CompletedTask;
        foreach (var (model, type) in models)
        {
            ct.ThrowIfCancellationRequested();
            yield return new() { Id = model, Name = model, Object = "model", Type = type, OwnedBy = id, Tags = ["real-time", "realtime-token"] };
        }
    }

    private JsonObject ReadOptions(JsonNode? envelope)
    {
        if (envelope is null) return new();
        if (envelope is not JsonObject obj) throw new ProviderRequestException("providerOptions must be an object.");
        return obj[id] is not { } native ? new() : native.DeepClone() as JsonObject
            ?? throw new ProviderRequestException($"providerOptions.{id} must be an object.");
    }
}
