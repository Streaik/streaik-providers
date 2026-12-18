using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.OpenAI.Models;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers.VIABLELab;

public static class VIABLELabRegistration
{
    public static IServiceCollection AddVIABLELab(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, VIABLELabProvider.Id, "https://api.viablelab.org/v1/");
        return services.AddProvider<VIABLELabProvider>(VIABLELabProvider.Id);
    }
}

internal sealed class VIABLELabProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), INativeChatOptionsProvider
{
    internal const string Id = "viablelab";
    private const string VettingSuffix = "/vetting";

    protected override bool AcceptChatOptionEnvelopes => true;
    private static bool IsVetting(string model) => model.EndsWith(VettingSuffix, StringComparison.OrdinalIgnoreCase);
    protected override string ChatEndpointFor(string model) => IsVetting(model) ? "chat/vetting" : base.ChatEndpointFor(model);

    protected override object BuildCompatiblePayload(ChatCompletionOptions request, bool stream)
    {
        var payload = NativeOptionsPayload.Build(request, Id, Json, stream, mediaOptions: true, legacyMetadata: true);
        if (IsVetting(request.Model))
        {
            var model = request.Model[..^VettingSuffix.Length];
            if (string.IsNullOrWhiteSpace(model)) throw new ProviderRequestException("VIABLELab vetting requires a model.");
            NativeMediaOptions.Set(payload, "model", model);
        }
        return payload;
    }

    public override IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request,
        IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => IsVetting(request.Model) ? throw new ProviderRequestException("VIABLELab vetting does not support streaming.", 422)
            : base.StreamChatAsync(request, headers, ct);

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (ConfiguredApiKey() is not { Length: > 0 } key || string.IsNullOrWhiteSpace(key)) yield break;
        var models = Property(await FetchModelsAsync(key, ct), "available_models");
        if (models.ValueKind != JsonValueKind.Array) throw new JsonException("Missing VIABLELab available_models array.");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in models.EnumerateArray())
        {
            var model = String(item, "id");
            if (string.IsNullOrWhiteSpace(model) || Property(item, "active").ValueKind == JsonValueKind.False || !seen.Add(model)) continue;
            var name = String(item, "name") ?? model;
            yield return Entry(model, name);
            if (!IsVetting(model) && seen.Add(model + VettingSuffix)) yield return Entry(model + VettingSuffix, name + " VETTING");

            Model Entry(string id, string label) => new()
            {
                Id = id, Name = label, Type = "language", OwnedBy = String(item, "owned_by") ?? Id,
                ContextWindow = Int(item, "context_window"), MaxTokens = Int(item, "max_output_tokens"), Description = String(item, "description")
            };
        }
    }

    private static int? Int(JsonElement item, string name)
        => Property(item, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) ? number : null;
}
