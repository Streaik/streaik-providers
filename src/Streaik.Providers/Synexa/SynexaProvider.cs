using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;
using static Streaik.Providers.NativeMediaOptions;

namespace Streaik.Providers.Synexa;

public static class SynexaRegistration
{
    public static IServiceCollection AddSynexa(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, SynexaProvider.Id, "https://api.synexa.ai/v1/");
        PublicMediaDelivery.AddClient(services, SynexaProvider.Assets);
        return services.AddProvider<SynexaProvider>(SynexaProvider.Id);
    }
}

internal sealed partial class SynexaProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IResponsesProvider, INativeChatOptionsProvider, IImageProvider, IStreamingImagesProvider, IVideoProvider
{
    internal const string Id = "synexa";
    internal const string Assets = Id + "-assets";
    private static readonly HashSet<string> Controls = new(StringComparer.OrdinalIgnoreCase)
        { "model", "input", "stream", "store", "background", "previous_response_id", "prediction" };

    public IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct) => StaticModelListing.ListAsync(Id, credentials.GetApiKey(Id), ct);

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (result, text, usage) = await PredictTextAsync(request, headers, ct);
        var wire = new AgentResponses(request.Model!, Id, createdAt: ProviderModelJson.ReadCreated(result));
        wire.Add(wire.Message(text));
        return wire.Complete(new { prediction = result }, usage);
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var (result, text, usage) = await PredictTextAsync(request, headers, ct);
        var wire = new AgentResponses(request.Model!, Id, createdAt: ProviderModelJson.ReadCreated(result));
        yield return wire.Created();
        foreach (var part in wire.Text(text)) yield return part;
        yield return wire.Finished(new { prediction = result }, usage);
    }

    private async Task<(JsonElement Result, string Text, ResponseUsage? Usage)> PredictTextAsync(ResponseRequest request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var choice = request.ToolChoice is JsonElement { ValueKind: JsonValueKind.String } element ? element.GetString() : request.ToolChoice as string;
        if (request.Tools?.Count > 0 || request.ToolChoice is not null && choice is not ("auto" or "none"))
            throw new ProviderRequestException("Synexa text predictions do not support client tools.", 422);
        if (request.PreviousResponseId is not null) throw new ProviderRequestException("Synexa requires the conversation history in each request.", 422);
        var input = AgentWireMetadata.ScopedOptions(request, Id, Controls);
        var system = new List<string>();
        var conversation = new List<string>();
        if (!string.IsNullOrWhiteSpace(request.Instructions)) system.Add(request.Instructions);
        if (!string.IsNullOrWhiteSpace(request.Input?.Text)) conversation.Add(request.Input.Text);
        foreach (var item in request.Input?.Items ?? [])
        {
            if (item is not ResponseInputMessage message) continue;
            var text = message.Content.Text ?? string.Join('\n', (message.Content.Parts ?? []).Select(part => part switch
            {
                InputTextPart value => value.Text,
                OutputTextPart value => value.Text,
                _ => throw new ProviderRequestException("Use native options for Synexa media inputs.", 422)
            }));
            if (string.IsNullOrWhiteSpace(text)) continue;
            if (message.Role is ResponseRole.System or ResponseRole.Developer) system.Add(text);
            else if (message.Role is ResponseRole.User or ResponseRole.Assistant) conversation.Add($"{message.Role.ToString().ToLowerInvariant()}: {text}");
        }
        if (conversation.Count == 0) throw new ProviderRequestException("Synexa text predictions require a prompt.");
        Set(input, "prompt", string.Join("\n\n", conversation));
        if (system.Count > 0) Set(input, "system_prompt", string.Join("\n\n", system));
        SetIf(input, "temperature", request.Temperature);
        SetIf(input, "top_p", request.TopP);
        SetIf(input, "max_tokens", request.MaxOutputTokens);
        SetIf(input, "max_new_tokens", request.MaxOutputTokens);

        var (prediction, key) = await RunPredictionAsync(request.Model!, input, headers, ct);
        var safe = SafeResult(AgentWireMetadata.Safe(prediction), key);
        var metrics = Property(safe, "metrics");
        var inputTokens = Count(metrics, "input_tokens", "prompt_tokens");
        var outputTokens = Count(metrics, "output_tokens", "completion_tokens");
        var total = Count(metrics, "total_tokens") ?? (inputTokens is { } i && outputTokens is { } o && i <= int.MaxValue - o ? i + o : null);
        return (safe, TextOutput(Property(safe, "output")), inputTokens is null && outputTokens is null && total is null
            ? null : new() { InputTokens = inputTokens, OutputTokens = outputTokens, TotalTokens = total });
    }

    private async Task<(JsonElement Prediction, string Key)> RunPredictionAsync(string model, Dictionary<string, JsonElement> input,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var wait = TakeWait(input);
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(wait.Seconds));
        var work = deadline.Token;
        try
        {
            var raw = await CreatePredictionAsync(client, model, input, key, headers, work);
            if (Terminal(raw)) return (RequireSuccess(raw, key), key);
            var path = PredictionPath(PredictionId(raw));
            if (wait.Block)
            {
                try
                {
                    raw = await NativeHttp.PostAsync<object, JsonElement>(client, path + "/wait", new { timeout = wait.Seconds }, Auth(key), headers, Json, work);
                }
                catch (HttpRequestException ex) when (ex.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden))
                {
                    // Some deployments do not implement blocking wait; keep polling the original prediction.
                }
            }
            while (!Terminal(raw))
            {
                await Task.Delay(wait.Interval, work);
                raw = await NativeHttp.GetAsync<JsonElement>(client, path, Auth(key), work);
            }
            return (RequireSuccess(raw, key), key);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new ProviderRequestException("Synexa prediction timed out.", 504);
        }
    }

    private static Task<JsonElement> CreatePredictionAsync(HttpClient client, string model, Dictionary<string, JsonElement> input, string key,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(model)) throw new ProviderRequestException("Synexa requires a model ID.");
        return NativeHttp.PostAsync<object, JsonElement>(client, "predictions", new { model, input }, Auth(key), headers, Json, ct);
    }

    private static Action<System.Net.Http.Headers.HttpRequestHeaders> Auth(string key) => headers => headers.Add("x-api-key", key);
    private static string? Status(JsonElement prediction) => String(prediction, "status")?.ToLowerInvariant();
    private static bool Failed(JsonElement prediction) => Status(prediction) is "failed" or "canceled" or "cancelled";
    private static bool Terminal(JsonElement prediction) => Status(prediction) == "succeeded" || Failed(prediction);
    private static bool ValidId(string? id) => id is { Length: > 0 and <= 512 } && !string.IsNullOrWhiteSpace(id)
        && id is not ("." or "..") && !id.Any(ch => char.IsControl(ch) || ch is '/' or '\\');
    private static string PredictionId(JsonElement prediction) => String(prediction, "id") is { } id && ValidId(id)
        ? id : throw new JsonException("Synexa did not return a valid prediction ID.");
    private static string PredictionPath(string id) => $"predictions/{Uri.EscapeDataString(id)}";

    private static JsonElement RequireSuccess(JsonElement prediction, string key)
    {
        if (!Failed(prediction)) return prediction;
        throw new IOException(Error(prediction, key));
    }

    private static string Error(JsonElement prediction, string key) => ProviderErrorText.Sanitize(ProviderErrorText.Message(Property(prediction, "error")), [key])
        ?? $"Synexa prediction ended with status '{Status(prediction)}'.";

    private static (bool Block, int Interval, int Seconds) TakeWait(Dictionary<string, JsonElement> input)
    {
        var name = input.Keys.FirstOrDefault(key => key.Equals("wait", StringComparison.OrdinalIgnoreCase));
        if (name is null || !input.Remove(name, out var wait) || wait.ValueKind == JsonValueKind.Null) return (true, 2000, 120);
        if (wait.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("Synexa wait must be an object.");
        var options = wait.EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.OrdinalIgnoreCase);
        return (!string.Equals(Option(options, "type"), "poll", StringComparison.OrdinalIgnoreCase),
            Number("intervalMs", 2000, 100, 5000), Number("timeoutSeconds", 120, 10, 600));

        int Number(string field, int fallback, int min, int max)
            => !options.TryGetValue(field, out var value) || value.ValueKind == JsonValueKind.Null ? fallback
                : value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? Math.Clamp(number, min, max)
                : throw new ProviderRequestException($"Synexa wait.{field} must be an integer.");
    }

    private static void SetIf<T>(Dictionary<string, JsonElement> input, string name, T value)
    {
        if (value is not null) Set(input, name, value);
    }

    private static string? Option(IReadOnlyDictionary<string, JsonElement> input, string name)
        => input.GetValueOrDefault(name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static int? Count(JsonElement raw, params string[] names)
    {
        foreach (var name in names)
            if (Property(raw, name) is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out var count) && count >= 0) return count;
        return null;
    }

    private static string TextOutput(JsonElement output) => output.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => "",
        JsonValueKind.String => output.GetString()!,
        JsonValueKind.Object => String(output, "text") ?? output.GetRawText(),
        JsonValueKind.Array => string.Join('\n', output.EnumerateArray().Select(TextOutput).Where(text => !string.IsNullOrWhiteSpace(text))),
        _ => output.GetRawText()
    };
}
