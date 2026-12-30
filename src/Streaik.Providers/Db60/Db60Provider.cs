using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using Streaik.Providers.Decisions;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class Db60Registration
{
    public static IServiceCollection AddDb60(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, Db60Provider.Id, "https://api.60db.ai/v1/");
        return services.AddProvider<Db60Provider>(Db60Provider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class Db60Provider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleSystemOneChat(clients, credentials, Id)
{
    internal const string Id = "db60";

    protected override object BuildCompatiblePayload(ChatCompletionOptions request, bool stream)
    {
        // 60dB defaults to streaming even when stream is omitted.
        var body = NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);
        // Vyas documents bare function definitions under singular `tool`. Preserve
        // native options and never flatten other tool types or coding-model tools.
        if (request.Model == "vyas" && !body.ContainsKey("tool") && body.GetValueOrDefault("tools") is { ValueKind: JsonValueKind.Array } tools
            && tools.EnumerateArray().All(t => String(t, "type") == "function" && Property(t, "function").ValueKind == JsonValueKind.Object))
        {
            body.Remove("tools");
            NativeMediaOptions.Set(body, "tool", tools.EnumerateArray().Select(t => t.GetProperty("function")));
        }
        return body;
    }

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
        using var client = CreateClient();
        var seen = new HashSet<(string, string)>();
        async Task<JsonElement> GetData(string path)
        {
            try
            {
                var result = await NativeHttp.GetAsync<JsonElement>(client, path, Bearer(key), ct);
                return Property(result, "data");
            }
            // A key need not have all of the independent agent, Judge and media scopes.
            catch (HttpRequestException e) when (e.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.NotFound)
            { return default; }
        }
        string? Label(JsonElement row, string field) => String(row, field) is { Length: > 0 } s && !s.Contains(key, StringComparison.Ordinal) ? s : null;

        foreach (var (path, type) in new[] { ("models", "language"), ("/judge/models", "decision"), ("/stt/models", "transcription"), ("tts/models", "speech") })
        {
            var data = await GetData(path);
            foreach (var row in Array(type == "decision" ? Property(data, "models") : data))
            {
                if (Label(row, type == "decision" ? "name" : "id") is not { } id || !seen.Add((id, type))) continue;
                var name = Label(row, "model_name") ?? Label(row, "name") ?? id;
                yield return new() { Id = id, Type = type, Name = name, Description = Label(row, "description"), OwnedBy = Id };
                if (type != "speech") continue;
                var tier = String(row, "category") switch { "cloned" => "fast", "professional" => "quality", _ => null };
                if (tier is null) continue;
                foreach (var voice in Array(await GetData($"/voices?model={tier}")))
                {
                    if (!Guid.TryParseExact(String(voice, "voice_id"), "D", out var uuid) || uuid == Guid.Empty) continue;
                    var preset = $"{id}/{uuid:D}";
                    if (!seen.Add((preset, type))) continue;
                    yield return new() { Id = preset, Name = $"{name} · {Label(voice, "name") ?? uuid.ToString()}", Type = type,
                        OwnedBy = Id, Description = Label(voice, "description") ?? Label(Property(voice, "labels"), "language_name"), Tags = ["voice"] };
                }
            }
        }

        for (var offset = 0; ;)
        {
            var data = await GetData($"/agents?limit=100&offset={offset}");
            var agents = Property(data, "agents");
            if (agents.ValueKind != JsonValueKind.Array || agents.GetArrayLength() == 0) yield break;
            var previous = seen.Count;
            foreach (var row in agents.EnumerateArray())
            {
                if (!Guid.TryParseExact(String(row, "id"), "D", out var agent) || agent == Guid.Empty) continue;
                var model = $"agents/{agent:D}";
                if (seen.Add((model, "audio"))) yield return new() { Id = model, Name = Label(row, "name") ?? model,
                    Type = "audio", OwnedBy = Id, Tags = ["realtime", "agent"] };
            }
            offset = checked(offset + agents.GetArrayLength());
            if (previous == seen.Count || ProviderModelJson.ReadInt32(data, "total") is not { } total || offset >= total) yield break;
        }
    }
}
