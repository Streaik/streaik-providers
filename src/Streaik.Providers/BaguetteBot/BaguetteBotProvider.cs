using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.BaguetteBot;

public static class BaguetteBotRegistration
{
    public static IServiceCollection AddBaguetteBot(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, BaguetteBotProvider.Id, (_, client) =>
        {
            client.BaseAddress = new Uri("https://api.baguettebot.com/");
            client.Timeout = Timeout.InfiniteTimeSpan; // Agent calls use a caller-linked deadline.
        });
        return services.AddProvider<BaguetteBotProvider>(BaguetteBotProvider.Id);
    }
}

internal sealed partial class BaguetteBotProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IResponsesProvider, INativeChatOptionsProvider
{
    internal const string Id = "baguettebot";
    private const int FileLimit = 30 * 1024 * 1024;
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase)
    { "agent_id", "operation", "after", "timeout_seconds", "poll_interval_ms", "download_paths", "live_view", "wait", "model", "stream",
        "content", "messages", "input", "store", "background", "previous_response_id", "conversation", "instructions", "tools", "tool_choice" };

    private sealed record FilePayload(string Name, string MediaType, string Url);
    private sealed record Upload(string Path, string Base64);
    private sealed record Plan(string Agent, string? Model, string Operation, Dictionary<string, JsonElement> Options,
        Dictionary<string, JsonElement> Body, IReadOnlyList<Upload> Files, string[] Downloads, bool Wait, int Timeout, int Poll)
    {
        internal string Path => $"v1/agents/{Uri.EscapeDataString(Agent)}";
        internal JsonElement AgentState { get; set; }
        internal List<JsonElement> Uploads { get; } = [];
    }

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        using var client = clients.CreateClient(Id);
        var key = RequiredKey(credentials, Id);
        var models = Rows(await SendJsonAsync(client, key, HttpMethod.Get, "v1/models", null, deadline.Token), "models")
            .Where(row => String(row, "id") is { Length: > 0 }).DistinctBy(row => String(row, "id")).ToDictionary(row => String(row, "id")!);
        var agents = Rows(await SendJsonAsync(client, key, HttpMethod.Get, "v1/agents?limit=500", null, deadline.Token), "agents");
        foreach (var (id, model) in models) yield return CatalogModel("model/" + id, id, model, default);
        foreach (var agent in agents.Where(row => String(row, "id") is { } id && ValidAgent(id)).DistinctBy(row => String(row, "id")))
        {
            var id = String(agent, "id")!;
            var model = String(agent, "model");
            yield return CatalogModel("agent/" + id, model, model is null ? default : models.GetValueOrDefault(model), agent);
        }
    }

    private static Model CatalogModel(string id, string? model, JsonElement native, JsonElement agent)
    {
        var agentId = String(agent, "id");
        var description = agentId is null ? $"BaguetteBot model {model}; execution requires an existing agent_id."
            : $"Persistent BaguetteBot agent {agentId}; underlying model: {model}.";
        var input = Property(native, "eur_per_million_input_tokens");
        var output = Property(native, "eur_per_million_output_tokens");
        if (input.ValueKind != JsonValueKind.Undefined || output.ValueKind != JsonValueKind.Undefined)
            description += $" Native pricing (EUR/million tokens): input={input}, output={output}.";
        return new() { Id = id, Name = String(agent, "name") ?? agentId ?? String(native, "name") ?? model ?? id, Type = "language", OwnedBy = "BaguetteBot",
            Description = description, Created = ProviderModelJson.ReadCreated(agent),
            ContextWindow = Property(native, "context_length") is { ValueKind: JsonValueKind.Number } size && size.TryGetInt32(out var value) ? value : null,
            Tags = Property(native, "vision").ValueKind == JsonValueKind.True ? ["agent", "stateful", "computer", "vision"] : ["agent", "stateful", "computer"] };
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var plan = BuildPlan(request, stream: false);
        using var deadline = Deadline(plan, ct);
        using var client = clients.CreateClient(Id);
        var key = RequiredKey(credentials, Id);
        var turn = await ExecuteAsync(client, key, plan, deadline.Token);
        var writer = new AgentResponses(request.Model!, Id);
        if (turn.Text is { Length: > 0 } text) writer.Add(writer.Message(text));
        foreach (var activity in Activities(plan, turn.Raw)) writer.Add(activity);
        return Result(writer, turn);
    }

    private static Plan BuildPlan(ResponseRequest request, bool stream)
    {
        var options = NativeMediaOptions.Read(Id, request.AdditionalProperties, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        var selected = ReadOption("agent_id");
        var slug = request.Model ?? "";
        var model = slug.StartsWith("model/", StringComparison.Ordinal) ? slug[6..] : null;
        var agent = slug.StartsWith("agent/", StringComparison.Ordinal) ? slug[6..] : model is { Length: > 0 } ? selected : null;
        if (agent is null || !ValidAgent(agent)) throw new ProviderRequestException("Select agent/{id} or model/{id} with a valid BaguetteBot agent_id.");
        if (selected is not null && selected != agent) throw new ProviderRequestException("BaguetteBot agent_id conflicts with the selected agent.");
        var operation = ReadOption("operation") ?? "messages";
        if (operation is not ("messages" or "stop" or "history" or "computer" or "live" or "download" or "screenshot"))
            throw new ProviderRequestException("Unsupported BaguetteBot operation.", 422);
        _ = ReadOption("after");
        var choice = request.ToolChoice is JsonElement { ValueKind: JsonValueKind.String } element ? element.GetString() : request.ToolChoice as string;
        if (!string.IsNullOrWhiteSpace(request.Instructions) || request.Tools?.Any() == true || request.ToolChoice is not null && choice is not ("auto" or "none")
            || request.Input?.Items?.OfType<ResponseInputMessage>().Any(message => message.Role is ResponseRole.System or ResponseRole.Developer) == true
            || request.Text is JsonElement textOptions && String(Property(textOptions, "format"), "type") is { } format && format != "text")
            throw new ProviderRequestException("BaguetteBot uses the existing agent's instructions and tools.", 422);

        var body = NativeMediaOptions.Read(Id, request.AdditionalProperties, Controls);
        var downloads = options.TryGetValue("download_paths", out var paths)
            ? paths.ValueKind == JsonValueKind.Array && paths.GetArrayLength() <= 16 && paths.EnumerateArray().All(value => value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()))
                ? paths.EnumerateArray().Select(value => value.GetString()!).ToArray()
                : throw new ProviderRequestException("BaguetteBot download_paths must be an array of at most sixteen nonempty paths.") : [];
        if (operation == "download" && downloads.Length == 0) throw new ProviderRequestException("BaguetteBot download requires download_paths.");
        if (options.TryGetValue("live_view", out var live) && live.ValueKind != JsonValueKind.Object)
            throw new ProviderRequestException("BaguetteBot live_view must be an object.");
        if (options.TryGetValue("wait", out var nativeWait) && nativeWait.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new ProviderRequestException("BaguetteBot wait must be a boolean.");
        var wait = !stream && nativeWait.ValueKind != JsonValueKind.False;
        var files = new List<Upload>();
        if (operation == "messages")
        {
            if (!stream && !wait && downloads.Length > 0) throw new ProviderRequestException("Download unfinished BaguetteBot output with a separate download operation.");
            var latest = request.Input?.Items?.OfType<ResponseInputMessage>().LastOrDefault(message => message.Role == ResponseRole.User);
            var parts = new List<string>();
            if ((latest?.Content.Text ?? request.Input?.Text) is { } text) parts.Add(text);
            foreach (var part in latest?.Content.Parts ?? [])
                if (part is InputTextPart input) parts.Add(input.Text);
                else if (part is InputFilePart file) files.Add(ReadUpload(file));
                else throw new ProviderRequestException("BaguetteBot accepts text and named inline files.", 422);
            var content = string.Join('\n', parts);
            if (string.IsNullOrWhiteSpace(content) || content.Length > 100_000)
                throw new ProviderRequestException("BaguetteBot requires a latest user task of 1–100000 characters.");
            if (files.Sum(file => (long)file.Base64.Length) > (FileLimit + 2L) / 3 * 4)
                throw new ProviderRequestException("BaguetteBot uploads exceed 30 MiB.", 413);
            NativeMediaOptions.Set(body, "content", content);
            NativeMediaOptions.Set(body, "wait", wait);
        }
        return new(agent, model, operation, options, body, files, downloads, wait, Positive("timeout_seconds", 900, 86400), Positive("poll_interval_ms", 1000, int.MaxValue));

        string? ReadOption(string name) => !options.TryGetValue(name, out var value) ? null : value.ValueKind == JsonValueKind.String
            ? value.GetString() : throw new ProviderRequestException($"BaguetteBot {name} must be a string.");
        int Positive(string name, int fallback, int max) => !options.TryGetValue(name, out var value) ? fallback
            : value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) && n > 0 && n <= max ? n
            : throw new ProviderRequestException($"BaguetteBot {name} must be a positive integer up to {max}.");
    }

    private static Upload ReadUpload(InputFilePart file)
    {
        if (string.IsNullOrWhiteSpace(file.Filename) || file.FileId is not null || file.FileUrl is not null || file.FileData is not { Length: > 0 } data)
            throw new ProviderRequestException("BaguetteBot files require an inline file_data and a filename containing the native path.", 422);
        if (data.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = data.IndexOf(',');
            if (comma < 0 || !data.AsSpan(0, comma).EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
                throw new ProviderRequestException("BaguetteBot data URLs must contain base64.");
            data = data[(comma + 1)..];
        }
        if (data.Length > (FileLimit + 2L) / 3 * 4 || !System.Buffers.Text.Base64.IsValid(data, out var length) || length is 0 or > FileLimit)
            throw new ProviderRequestException("BaguetteBot files must contain valid, nonempty base64 no larger than 30 MiB.");
        return new(file.Filename, data);
    }

    private static CancellationTokenSource Deadline(Plan plan, CancellationToken ct)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(plan.Timeout));
        return deadline;
    }

    private static bool ValidAgent(string id) => id.Length is > 0 and <= 256 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    private static string Required(JsonElement raw, string field) => String(raw, field) is { Length: > 0 } value ? value
        : throw new JsonException($"BaguetteBot response is missing {field}.");

    private static JsonElement.ArrayEnumerator Rows(JsonElement raw, string field)
    {
        var values = raw.ValueKind == JsonValueKind.Array ? raw : Property(raw, "data");
        if (values.ValueKind != JsonValueKind.Array) values = Property(raw, field);
        if (values.ValueKind != JsonValueKind.Array) throw new JsonException($"BaguetteBot did not return a {field} list.");
        return values.EnumerateArray();
    }

    private static HttpRequestMessage Request(string key, HttpMethod method, string path, object? body = null)
    {
        var request = new HttpRequestMessage(method, path);
        NativeHttp.Bearer(key)(request.Headers);
        if (body is not null) request.Content = JsonContent.Create(body, options: Json);
        return request;
    }

    private static async Task<JsonElement> SendJsonAsync(HttpClient client, string key, HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var request = Request(key, method, path, body);
        using var response = await NativeHttp.SendAsync(client, request, ct);
        if (response.StatusCode == HttpStatusCode.NoContent) return JsonSerializer.SerializeToElement(new { }, Json);
        var raw = await NativeHttp.ReadAsync<JsonElement>(response, Json, ct);
        if (Property(raw, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) && String(raw, "status") is not "blocked")
            throw new JsonException("BaguetteBot returned a native error.");
        return NativeMediaOptions.SafeResult(AgentWireMetadata.Safe(raw), key);
    }
}
