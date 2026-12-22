using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

internal sealed class NimblesiteAcp(HttpClient client, string path, string key)
{
    private const string ConnectionHeader = "Acp-Connection-Id";
    private const string SessionHeader = "Acp-Session-Id";
    private readonly CookieContainer cookies = new();
    private readonly Uri address = new(client.BaseAddress!, path);
    public string? Connection { get; private set; }
    public string[] Cookies => cookies.GetCookies(address).Select(cookie => $"{cookie.Name}={cookie.Value}").ToArray();

    public static Action<HttpRequestHeaders> Authenticate(string key) => headers => headers.Add("X-API-Key", key);

    public void Reattach(string connection, string[] savedCookies)
    {
        Connection = connection;
        foreach (var cookie in savedCookies) cookies.SetCookies(address, cookie);
    }

    public static object Request(int id, string method, object parameters) => new { jsonrpc = "2.0", id, method, @params = parameters };

    public async Task<JsonElement> CallAsync(int id, string method, object parameters, CancellationToken ct)
    {
        await foreach (var rpc in ExchangeAsync(Request(id, method, parameters), null, ct))
            if (IsReply(rpc, id)) return Result(rpc, key);
        throw new IOException($"Nimblesite did not return an ACP response for {method}.");
    }

    public async IAsyncEnumerable<JsonElement> ExchangeAsync(object message, string? session, [EnumeratorCancellation] CancellationToken ct)
    {
        // ACP HTTP delivers replies and notifications on a GET stream when it negotiated a connection ID.
        // Open the scoped listener before posting so a fast reply cannot outrun the listener.
        using var listener = Connection is null ? null : await ListenAsync(session, ct);
        using var request = NativeHttp.Post(path, message, Authenticate(key), NoHeaders, Json, "application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        using var response = await SendAsync(request, session, ct);
        if (Connection is null && response.Headers.TryGetValues(ConnectionHeader, out var values))
        {
            var supplied = values.SingleOrDefault();
            Connection = supplied is { Length: > 0 and <= 256 } && supplied.All(c => c is > ' ' and < '\u007f' and not ',')
                ? supplied : throw new JsonException("Invalid Nimblesite ACP connection ID.");
        }

        if (response.StatusCode is HttpStatusCode.Accepted or HttpStatusCode.NoContent)
        {
            if (listener is null) throw new IOException("Nimblesite did not negotiate an ACP event stream.");
            await foreach (var frame in NativeHttp.ReadNamedSseAsync(listener, ct)) yield return JsonSerializer.Deserialize<JsonElement>(frame.Data, Json);
        }
        else if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
        {
            await foreach (var frame in NativeHttp.ReadNamedSseAsync(response, ct)) yield return JsonSerializer.Deserialize<JsonElement>(frame.Data, Json);
        }
        else yield return await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
    }

    private async Task<HttpResponseMessage> ListenAsync(string? session, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        Authenticate(key)(request.Headers);
        request.Headers.Accept.ParseAdd("text/event-stream");
        var response = await SendAsync(request, session, ct);
        if (response.Content.Headers.ContentType?.MediaType == "text/event-stream") return response;
        response.Dispose();
        throw new IOException("Nimblesite did not open an ACP event stream.");
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, string? session, CancellationToken ct)
    {
        request.Version = HttpVersion.Version20;
        request.VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher;
        if (Connection is not null)
        {
            request.Headers.Add(ConnectionHeader, Connection);
            if (session is not null) request.Headers.Add(SessionHeader, session);
        }
        if (cookies.GetCookieHeader(address) is { Length: > 0 } header) request.Headers.Add("Cookie", header);
        var response = await NativeHttp.SendAsync(client, request, ct, error => String(error, "message")?.Replace(key, "[redacted]", StringComparison.Ordinal));
        if (response.Headers.TryGetValues("Set-Cookie", out var values))
            foreach (var value in values)
                try { cookies.SetCookies(address, value); } catch (CookieException) { }
        return response;
    }

    public static bool IsReply(JsonElement rpc, int id) => String(rpc, "method") is null
        && Property(rpc, "id") is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out var actual) && actual == id;

    public static JsonElement Result(JsonElement rpc, string key)
    {
        if (Property(rpc, "error") is { ValueKind: JsonValueKind.Object } error)
        {
            var data = Property(error, "data");
            var status = Property(data, "status") is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var code)
                && code is >= 400 and <= 599 ? code : 502;
            throw new ProviderRequestException(String(error, "message")?.Replace(key, "[redacted]", StringComparison.Ordinal)
                ?? "Nimblesite ACP request failed.", status);
        }
        return Property(rpc, "result") is { ValueKind: JsonValueKind.Object } result
            ? result : throw new JsonException("Missing Nimblesite ACP result.");
    }

    private static readonly IReadOnlyDictionary<string, string> NoHeaders = new Dictionary<string, string>();
}
