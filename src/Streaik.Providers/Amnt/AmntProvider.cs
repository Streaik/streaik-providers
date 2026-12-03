using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class AmntRegistration
{
    public static IServiceCollection AddAmnt(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, AmntProvider.Id, (_, client) =>
        {
            client.BaseAddress = new("https://www.amnt.io/");
            client.Timeout = TimeSpan.FromSeconds(310);
        });
        PublicMediaDelivery.AddClient(services, AmntProvider.Delivery);
        return services.AddProvider<AmntProvider>(AmntProvider.Id);
    }
}

internal sealed partial class AmntProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : IModelListingProvider, IResponsesProvider, INativeChatOptionsProvider, IImageModelRoutingProvider, IStreamingImagesProvider
{
    internal const string Id = "amnt";
    internal const string Delivery = "amnt-delivery";
    private const string Svg = "amnt-svg-1.1";
    private const string Vectorize = "svg/vectorize";

    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (credentials.GetApiKey(Id) is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        yield return new() { Id = Svg, Name = "AMNT SVG 1.1", Type = "image", OwnedBy = "Amnt" };
        yield return new() { Id = Vectorize, Name = "AMNT SVG vectorize", Type = "image", OwnedBy = "Amnt" };
        using var client = clients.CreateClient(Id);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var offset = 0; ; offset = checked(offset + 100))
        {
            var body = await NativeHttp.GetAsync<JsonElement>(client, $"api/v1/agents?limit=100&offset={offset}", NativeHttp.Bearer(key), ct);
            var agents = Property(body, "agents");
            if (agents.ValueKind != JsonValueKind.Array) throw new JsonException("Missing Amnt agents array.");
            var advanced = false;
            foreach (var item in agents.EnumerateArray())
            {
                if (String(item, "agent") is not { } agent || !ValidAgent(agent) || !seen.Add(agent)) continue;
                advanced = true;
                yield return new() { Id = $"agents/{agent}", Name = String(item, "name") ?? agent, OwnedBy = "Amnt",
                    Type = "language", Description = String(item, "description"), Tags = ["agent", String(item, "connector") ?? "unknown"] };
            }
            if (agents.GetArrayLength() == 0 || Property(body, "total") is not { ValueKind: JsonValueKind.Number } total
                || !total.TryGetInt32(out var count) || offset + 100L >= count) yield break;
            if (!advanced) throw new JsonException("Amnt agent pagination did not advance.");
        }
    }

    public async Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var (tool, text, metadata) = await RunAsync(request, ct);
        var response = new AgentResponses(request.Model!, Id);
        response.Add(tool);
        if (text is not null) response.Add(response.Message(text));
        return response.Complete(metadata);
    }

    public async IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        // /run returns a single result. Streaming replays that one paid call.
        var (tool, text, metadata) = await RunAsync(request, ct);
        var response = new AgentResponses(request.Model!, Id);
        yield return response.Created();
        var index = response.NextIndex;
        yield return response.StartTool(new ResponseMcpCallItem { Id = tool.Id, Name = tool.Name, Arguments = tool.Arguments,
            ServerLabel = Id, Status = "in_progress" });
        yield return response.EndTool(index, tool);
        if (text is not null)
        {
            index = response.NextIndex;
            foreach (var part in response.StartText()) yield return part;
            if (text.Length > 0) yield return response.TextDelta(index, text);
            foreach (var part in response.EndText(index, text)) yield return part;
        }
        yield return response.Finished(metadata);
    }

    private async Task<(ResponseMcpCallItem Tool, string? Text, object Metadata)> RunAsync(ResponseRequest request, CancellationToken ct)
    {
        const string prefix = "agents/";
        if (request.Model is not { } model || !model.StartsWith(prefix, StringComparison.Ordinal) || !ValidAgent(model[prefix.Length..]))
            throw new ProviderRequestException("Expected Amnt model amnt/agents/{handle}/{slug}.");
        var agent = model[prefix.Length..];
        var text = AgentResponses.LatestText(request);
        var settings = AgentResponses.Options(request, Id);
        var input = settings.TryGetValue("input", out var native) ? native : settings.Count == 0 ? default : JsonSerializer.SerializeToElement(settings, Json);
        if (!string.IsNullOrWhiteSpace(text))
        {
            try { using var parsed = JsonDocument.Parse(text); input = parsed.RootElement.Clone(); }
            catch (JsonException) { input = JsonSerializer.SerializeToElement(new { prompt = text }); }
        }
        if (input.ValueKind != JsonValueKind.Object) throw new ProviderRequestException("Amnt agent input must be a JSON object.");
        var key = RequiredKey(credentials, Id);
        using var client = clients.CreateClient(Id);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(310));
        var (raw, headers) = await NativeHttp.PostJsonAsync(client, "api/v1/run", new { agent, input }, NativeHttp.Bearer(key), EmptyHeaders, Json, deadline.Token);
        if (Property(raw, "success").ValueKind != JsonValueKind.True) throw new IOException("Amnt agent run did not succeed.");
        var safe = NativeMediaOptions.SafeResult(raw, key);
        var output = Property(safe, "output");
        if (output.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) throw new JsonException("Amnt agent returned no output.");
        var images = Array(Property(output, "images")).Where(value => value.ValueKind == JsonValueKind.String)
            .Select(value => value.GetString()!).Where(url => Uri.TryCreate(url, UriKind.Absolute, out var uri)
                && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0).ToArray();
        var outputText = String(output, "text") ?? (images.Length > 0 ? null : output.GetRawText());
        var tool = new ResponseMcpCallItem { Id = $"amnt_{Guid.NewGuid():N}", Name = "amnt_run_agent", ServerLabel = Id,
            Arguments = NativeMediaOptions.SafeResult(input, key).GetRawText(), Output = safe, Status = "completed" };
        return (tool, outputText, new { agent, raw = safe, images, headers = NativeHttp.SafeResponseMetadataHeaders(headers) });
    }

    private static readonly IReadOnlyDictionary<string, string> EmptyHeaders = new Dictionary<string, string>();

    private static bool ValidAgent(string id) => id.Split('/') is [var handle, var slug] && Segment(handle) && Segment(slug);
    private static bool Segment(string part) => part.Length > 0 && part.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}
