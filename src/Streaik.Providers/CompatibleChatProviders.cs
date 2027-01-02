using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Streaik.ChatCompletions.Models;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;
using static Streaik.Providers.MediaHttp;

namespace Streaik.Providers;

public static class CompatibleChatProviderRegistration
{
    public static IServiceCollection AddNRPNautilus(this IServiceCollection services)
        => Add<NRPNautilus>(services, "nrpnautilus", "https://ellm.nrp-nautilus.io/v1/");

    public static IServiceCollection AddOmniaKey(this IServiceCollection services)
        => Add<OmniaKey>(services, "omniakey", "https://omniakey.com/v1/", "anthropic-version", "anthropic-beta");

    public static IServiceCollection AddOpenLimits(this IServiceCollection services)
        => Add<OpenLimits>(services, "openlimits", "https://openlimits.app/v1/", "anthropic-version", "anthropic-beta");

    public static IServiceCollection AddPrimeIntellect(this IServiceCollection services)
    {
        services.AddMemoryCache();
        return Add<PrimeIntellectProvider>(services, PrimeIntellectProvider.Id, "https://api.pinference.ai/api/v1/");
    }

    public static IServiceCollection AddRadiance(this IServiceCollection services)
        => Add<RadianceProvider>(services, RadianceProvider.Id, "https://api.radiance.cloud/v1/");

    public static IServiceCollection AddRoutePlex(this IServiceCollection services)
        => Add<RoutePlexProvider>(services, RoutePlexProvider.Id, "https://api.routeplex.com/v1/");

    public static IServiceCollection AddSolheim(this IServiceCollection services)
        => Add<Solheim>(services, "solheim", "https://api.solheim.ai/v1/");

    public static IServiceCollection AddEZOLabs(this IServiceCollection services)
    {
        InferenceResponseHeaders.Register(services, "ezolabs", "x-sbr-ignored", "retry-after");
        return Add<EZOLabs>(services, "ezolabs", "https://router.ezo.dev/v1/", "Idempotency-Key");
    }

    public static IServiceCollection AddTrueOpen(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, TrueOpenProvider.Id, (_, client) =>
        {
            client.BaseAddress = new Uri("https://llm.trueopen.ai/v1/");
            client.Timeout = TimeSpan.FromMinutes(16);
        });
        return services.AddProvider<TrueOpenProvider>(TrueOpenProvider.Id);
    }

    public static IServiceCollection AddLexiCo(this IServiceCollection services)
        => Add<LexiCo>(services, "lexico", "https://api.lexisaas.com/v1/");

    public static IServiceCollection AddMia21(this IServiceCollection services)
        => Add<Mia21>(services, "mia21", "https://api.mia21.com/v1/");

    public static IServiceCollection AddDeepSeek(this IServiceCollection services)
        => Add<DeepSeek>(services, "deepseek", "https://api.deepseek.com/", "anthropic-version", "anthropic-beta");

    public static IServiceCollection AddKraftonAI(this IServiceCollection services)
        => Add<KraftonAI>(services, "kraftonai", "https://raon-api.krafton.ai/v1/", "anthropic-version");

    public static IServiceCollection AddGroq(this IServiceCollection services)
        => Add<GroqProvider>(services, "groq", "https://api.groq.com/openai/v1/");

    public static IServiceCollection AddTogether(this IServiceCollection services)
    {
        services.AddMemoryCache();
        PublicMediaDelivery.AddClient(services, TogetherProvider.VideoAssets);
        return Add<TogetherProvider>(services, TogetherProvider.Id, "https://api.together.ai/v1/", "anthropic-version", "anthropic-beta");
    }

    public static IServiceCollection AddCerebras(this IServiceCollection services)
        => Add<Cerebras>(services, "cerebras", "https://api.cerebras.ai/v1/");

    public static IServiceCollection AddPlamo(this IServiceCollection services)
        => Add<Plamo>(services, "plamo", "https://api.platform.preferredai.jp/v1/");

    public static IServiceCollection AddLLM7(this IServiceCollection services)
        => Add<LLM7>(services, "llm7", "https://api.llm7.io/v1/");

    public static IServiceCollection AddAPIyi(this IServiceCollection services)
        => Add<APIyi>(services, "apiyi", "https://api.apiyi.com/v1/");

    public static IServiceCollection AddAiApiWorld(this IServiceCollection services)
        => Add<AiApiWorld>(services, "aiapiworld", "https://aiapi.world/v1/");

    public static IServiceCollection AddAndyAPI(this IServiceCollection services)
        => Add<AndyAPI>(services, "andyapi", "https://andy.mindcraft-ce.com/api/v1/");

    public static IServiceCollection AddARWriter(this IServiceCollection services)
        => Add<ARWriter>(services, "arwriter", "https://api.arwriter.ai/v1/");

    public static IServiceCollection AddCometAPI(this IServiceCollection services)
        => Add<CometApiProvider>(services, "cometapi", "https://api.cometapi.com/v1/", "anthropic-version", "anthropic-beta");

    public static IServiceCollection AddIndieRouter(this IServiceCollection services)
        => Add<IndieRouter>(services, "indierouter", "https://api.indierouter.ai/v1/", "anthropic-version", "anthropic-beta");

    public static IServiceCollection AddKeiInference(this IServiceCollection services)
        => Add<KeiInference>(services, "keiinference", "https://kei.ai.id/v1/");

    public static IServiceCollection AddAskCodi(this IServiceCollection services)
        => Add<AskCodi>(services, "askcodi", "https://api.askcodi.com/v1/");

    public static IServiceCollection AddDedalusLabs(this IServiceCollection services)
        => Add<DedalusLabs>(services, "dedaluslabs", "https://api.dedaluslabs.ai/v1/");

    public static IServiceCollection AddCailos(this IServiceCollection services)
        => Add<Cailos>(services, "cailos", "https://cailos.com/v1/");

    public static IServiceCollection AddUnbound(this IServiceCollection services)
        => Add<Unbound>(services, "unbound", "https://api.getunbound.ai/v1/");

    public static IServiceCollection AddRunAPI(this IServiceCollection services)
        => Add<RunAPI>(services, "runapi", "https://runapi.co/v1/");

    public static IServiceCollection AddPublicAI(this IServiceCollection services)
        => Add<PublicAI>(services, "publicai", "https://api.publicai.co/v1/");

    public static IServiceCollection AddChatQT(this IServiceCollection services)
        => Add<ChatQT>(services, "chatqt", "https://api.chatqt.com/api/v1/");

    public static IServiceCollection AddBrainiall(this IServiceCollection services)
        => Add<Brainiall>(services, "brainiall", "https://api.brainiall.com/v1/");

    public static IServiceCollection AddClod(this IServiceCollection services)
        => Add<Clod>(services, "clod", "https://newapp.clod.io/v1/");

    public static IServiceCollection AddNvidia(this IServiceCollection services)
        => Add<Nvidia>(services, "nvidia", "https://integrate.api.nvidia.com/v1/");

    public static IServiceCollection AddMoonshot(this IServiceCollection services)
        => Add<MoonshotProvider>(services, MoonshotProvider.Id, "https://api.moonshot.ai/v1/", "anthropic-version", "anthropic-beta");

    public static IServiceCollection AddChutes(this IServiceCollection services)
        => Add<Chutes>(services, "chutes", "https://llm.chutes.ai/v1/");

    public static IServiceCollection AddCheapGrok(this IServiceCollection services)
        => Add<CheapGrok>(services, "cheapgrok", "https://cheapgrok.com/v1/");

    public static IServiceCollection AddCloudRift(this IServiceCollection services)
        => Add<CloudRift>(services, "cloudrift", "https://inference.cloudrift.ai/v1/");

    public static IServiceCollection AddLegionEdge(this IServiceCollection services)
        => Add<LegionEdge>(services, "legionedge", "https://inference.legionedge.ai/v1/");

    public static IServiceCollection AddCrusoe(this IServiceCollection services)
        => Add<Crusoe>(services, "crusoe", "https://api.inference.crusoecloud.com/v1/");

    public static IServiceCollection AddDandolo(this IServiceCollection services)
        => Add<Dandolo>(services, "dandolo", "https://api.dandolo.ai/api/v1/");

    public static IServiceCollection AddBlockRun(this IServiceCollection services)
        => Add<BlockRun>(services, "blockrun", "https://blockrun.ai/api/v1/");

    public static IServiceCollection AddDeepbricks(this IServiceCollection services)
        => Add<Deepbricks>(services, "deepbricks", "https://api.deepbricks.ai/v1/");

    public static IServiceCollection AddEdgee(this IServiceCollection services)
        => Add<Edgee>(services, "edgee", "https://api.edgee.ai/v1/", "anthropic-version", "anthropic-beta");

    public static IServiceCollection AddParticle(this IServiceCollection services)
        => Add<Particle>(services, "particle", "https://api.particle.ai/v1/");

    public static IServiceCollection AddLutheos(this IServiceCollection services)
        => Add<Lutheos>(services, "lutheos", "https://lutheos.com/v1/", "anthropic-version", "anthropic-beta");

    public static IServiceCollection AddHeabsy(this IServiceCollection services)
        => Add<Heabsy>(services, "heabsy", "https://api.heabsy.com/v1/", "anthropic-version", "anthropic-beta");

    public static IServiceCollection AddPicklyone(this IServiceCollection services)
        => Add<Picklyone>(services, "picklyone", "https://api.picklyone.com/v1/", "anthropic-version", "anthropic-beta");

    public static IServiceCollection AddMangoBoost(this IServiceCollection services)
        => Add<MangoBoost>(services, "mangoboost", "https://api.mangoboost.io/v1/", "anthropic-version", "anthropic-beta");

    public static IServiceCollection AddTokenSpend(this IServiceCollection services)
        => Add<TokenSpend>(services, "tokenspend", "https://api.tokenspend.dev/v1/", "anthropic-version", "anthropic-beta");

    public static IServiceCollection AddHush(this IServiceCollection services)
        => Add<Hush>(services, "hush", "https://www.hushcompute.xyz/v1/");

    public static IServiceCollection AddEAGM(this IServiceCollection services)
        => Add<EAGM>(services, "eagm", "https://api.eagmgroup.com/v1/");

    public static IServiceCollection AddASIOne(this IServiceCollection services)
        => Add<ASIOne>(services, "asione", "https://api.asi1.ai/v1/");

    public static IServiceCollection AddAvian(this IServiceCollection services)
        => Add<Avian>(services, "avian", "https://api.avian.io/v1/");

    public static IServiceCollection AddFoureverland(this IServiceCollection services)
        => Add<Foureverland>(services, "foureverland", "https://ai.api.4everland.org/api/v1/");

    public static IServiceCollection AddGetGoAPI(this IServiceCollection services)
        => Add<GetGoAPI>(services, "getgoapi", "https://api.getgoapi.com/v1/");

    public static IServiceCollection AddArkRoute(this IServiceCollection services)
        => Add<ArkRoute>(services, "arkroute", "https://api.ark-route.com/v1/");

    public static IServiceCollection AddBergetAI(this IServiceCollection services)
        => Add<BergetAIProvider>(services, "bergetai", "https://api.berget.ai/v1/");

    public static IServiceCollection AddSEALION(this IServiceCollection services)
        => Add<SEALION>(services, "sealion", "https://api.sea-lion.ai/v1/");

    public static IServiceCollection AddGoogle(this IServiceCollection services)
        => Add<GoogleGeminiProvider>(services, "google", "https://generativelanguage.googleapis.com/");

    public static IServiceCollection AddSpaceXSI(this IServiceCollection services)
    {
        PublicMediaDelivery.AddClient(services, SpaceXSIProvider.VideoAssets);
        return Add<SpaceXSIProvider>(services, SpaceXSIProvider.Id, "https://api.x.ai/");
    }

    private static IServiceCollection Add<T>(IServiceCollection services, string id, string address, params string[] headers) where T : CompatibleChatProvider
    {
        ProviderServiceCollectionExtensions.AddClient(services, id, address);
        return services.AddProvider<T>(id, headers);
    }

    private sealed class NRPNautilus(IHttpClientFactory clients, IProviderCredentials credentials)
        : PublicCatalogChatProvider(clients, credentials, "nrpnautilus");

    private abstract class ScopedTextProvider(IHttpClientFactory clients, IProviderCredentials credentials, string id)
        : CompatibleTextProvider(clients, credentials, id, "messages", nativeOptionEnvelopes: true, errorCode: OpenAIErrorCode), INativeChatOptionsProvider
    {
        public bool UsesScopedChatOptions => true;
        protected override bool AcceptChatOptionEnvelopes => true;
        protected override string ReadModelType(JsonElement model) => "language";
    }

    private sealed class OmniaKey(IHttpClientFactory clients, IProviderCredentials credentials)
        : ScopedTextProvider(clients, credentials, "omniakey");

    private sealed class OpenLimits(IHttpClientFactory clients, IProviderCredentials credentials)
        : ScopedTextProvider(clients, credentials, "openlimits")
    {
        protected override bool HasPublicCatalog => true;

        protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
        {
            using var client = CreateClient();
            return await NativeHttp.GetAsync<JsonElement>(client, "models", static _ => { }, ct);
        }
    }

    private sealed class DeepSeek(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleTextProvider(clients, credentials, "deepseek", "anthropic/v1/messages");

    private sealed class KraftonAI(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleTextProvider(clients, credentials, "kraftonai", "messages", nativeOptionEnvelopes: true, messagesApiKeyOnly: true)
    {
        protected override string ReadModelType(JsonElement model) => "language";
        protected override bool AcceptChatOptionEnvelopes => true;

        protected override void PrepareCompatibleRequest(ChatCompletionOptions request)
        {
            base.PrepareCompatibleRequest(request);
            // Raon emits reasoning but expects reasoning_content on replay, including tool turns.
            foreach (var message in request.Messages)
                if (message.Role == "assistant" && message.AdditionalProperties is { } fields
                    && fields.Remove("reasoning", out var reasoning))
                    fields.TryAdd("reasoning_content", reasoning);
        }
    }

    private sealed class IndieRouter(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleTextProvider(clients, credentials, "indierouter", "messages", nativeOptionEnvelopes: true, errorCode: OpenAIErrorCode)
    {
        // The default catalog is chat-only; other kinds require an explicit query.
        protected override string ReadModelType(JsonElement model) => "language";
        protected override bool AcceptChatOptionEnvelopes => true;
    }

    private sealed class KeiInference(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleChatProvider(clients, credentials, "keiinference", errorCode: OpenAIErrorCode), INativeChatOptionsProvider
    {
        // Each entry is a key-entitled Chat Completions combo, not a standalone model modality.
        protected override string ReadModelType(JsonElement model) => "language";
        protected override bool AcceptChatOptionEnvelopes => true;
    }

    private static string? OpenAIErrorCode(JsonElement body)
    {
        var error = Property(body, "error");
        return ProviderErrorText.ReadString(Property(error, "code")) ?? ProviderErrorText.ReadString(Property(error, "type"));
    }

    private sealed class Particle(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleChatProvider(clients, credentials, "particle"), INativeChatOptionsProvider
    {
        protected override bool AcceptChatOptionEnvelopes => true;
    }

    private sealed class Lutheos(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleChatProvider(clients, credentials, "lutheos"), IMessagesProvider, INativeChatOptionsProvider
    {
        private readonly BearerTextEndpoints _messages = new(clients, credentials, "lutheos", defaultAnthropicVersion: "2023-06-01",
            providerOptionsEnvelope: true, legacyMetadata: true);

        protected override bool AcceptChatOptionEnvelopes => true;

        public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
            => _messages.CreateMessageAsync(request, headers, ct);

        public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
            => _messages.StreamMessageAsync(request, headers, ct);
    }

    private sealed class Heabsy(IHttpClientFactory clients, IProviderCredentials credentials)
        : ChatAndMessages(clients, credentials, "heabsy");

    private sealed class Picklyone(IHttpClientFactory clients, IProviderCredentials credentials)
        : ChatAndMessages(clients, credentials, "picklyone");

    // These providers do not have a native Responses endpoint.
    private abstract class ChatAndMessages(IHttpClientFactory clients, IProviderCredentials credentials, string id)
        : CompatibleChatProvider(clients, credentials, id), IMessagesProvider, INativeChatOptionsProvider
    {
        private readonly BearerTextEndpoints _messages = new(clients, credentials, id, defaultAnthropicVersion: "2023-06-01",
            providerOptionsEnvelope: true, legacyMetadata: true);

        protected override bool AcceptChatOptionEnvelopes => true;

        public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
        {
            if (ConfiguredApiKey() is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
            var listing = await FetchModelsAsync(key, ct);
            foreach (var item in Array(Property(listing, "data")))
            {
                var model = String(item, "id");
                if (string.IsNullOrWhiteSpace(model) || Property(item, "active").ValueKind == JsonValueKind.False) continue;
                yield return new() { Id = model, Name = String(item, "name") ?? model, OwnedBy = String(item, "owned_by") ?? ProviderId,
                    Type = "language", Description = String(item, "description"), Created = ProviderModelJson.ReadCreated(item) };
            }
        }

        public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
            => _messages.CreateMessageAsync(request, headers, ct);

        public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
            => _messages.StreamMessageAsync(request, headers, ct);
    }

    private sealed class MangoBoost(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleChatProvider(clients, credentials, "mangoboost"), IMessagesProvider, INativeChatOptionsProvider
    {
        private readonly BearerTextEndpoints _messages = new(clients, credentials, "mangoboost", defaultAnthropicVersion: "2023-06-01",
            providerOptionsEnvelope: true, legacyMetadata: true, messagesApiKeyOnly: true);

        protected override bool AcceptChatOptionEnvelopes => true;

        public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
            => _messages.CreateMessageAsync(request, headers, ct);

        public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
            => _messages.StreamMessageAsync(request, headers, ct);
    }

    private sealed class TokenSpend(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleTextProvider(clients, credentials, "tokenspend", "messages", nativeOptionEnvelopes: true)
    {
        protected override bool AcceptChatOptionEnvelopes => true;
    }

    private sealed class Hush(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleChatProvider(clients, credentials, "hush"), IResponsesProvider, INativeChatOptionsProvider
    {
        private readonly BearerTextEndpoints _responses = new(clients, credentials, "hush", providerOptionsEnvelope: true, legacyMetadata: true);

        protected override bool AcceptChatOptionEnvelopes => true;

        public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
            => _responses.CreateResponseAsync(request, headers, ct);

        public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
            => _responses.StreamResponseAsync(request, headers, ct);

        public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
        {
            if (ConfiguredApiKey() is not { } key || string.IsNullOrWhiteSpace(key)) yield break;
            var listing = await FetchModelsAsync(key, ct);
            foreach (var item in Array(Property(listing, "data")))
            {
                if (String(item, "id") is not { } id || string.IsNullOrWhiteSpace(id) || Property(item, "active").ValueKind == JsonValueKind.False) continue;
                var pricing = Property(item, "pricing");
                var input = Price(Property(pricing, "input"));
                var output = Price(Property(pricing, "output"));
                yield return new Model
                {
                    Id = id, Name = String(item, "display_name") ?? id, OwnedBy = String(item, "owned_by") ?? "hush", Type = "language",
                    Description = String(item, "description"), Created = ProviderModelJson.ReadCreated(item),
                    ContextWindow = ReadLimit(item, "context_window"), MaxTokens = ReadLimit(item, "max_output_tokens"),
                    Pricing = input is null && output is null ? null : new() { Input = input ?? 0m, Output = output ?? 0m }
                };
            }
        }

        private static int? ReadLimit(JsonElement item, string name)
            => Property(item, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var limit) ? limit : null;

        // Hush reports microdollars per million tokens; the catalog expects dollars per token.
        private static decimal? Price(JsonElement value)
            => ProviderPrices.TokenPrice(value) is >= 0 and var price ? price / 1_000_000_000_000m : null;
    }

    private sealed class Edgee(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleTextProvider(clients, credentials, "edgee", "messages")
    {
        protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
        {
            using var client = CreateClient();
            return await NativeHttp.GetAsync<JsonElement>(client, "models", static _ => { }, ct);
        }
    }
    private sealed class EAGM(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleChatProvider(clients, credentials, "eagm"), INativeChatOptionsProvider
    {
        protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
        {
            using var client = CreateClient();
            return await NativeHttp.GetAsync<JsonElement>(client, "models", static _ => { }, ct);
        }
    }
    private sealed class Cerebras(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleChatProvider(clients, credentials, "cerebras"), INativeChatOptionsProvider;

    private sealed class Plamo(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleChatProvider(clients, credentials, "plamo"), INativeChatOptionsProvider
    {
        protected override bool AcceptChatOptionEnvelopes => true;
    }

    private sealed class LLM7(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleChatProvider(clients, credentials, "llm7"), INativeChatOptionsProvider
    {
        protected override bool HasPublicCatalog => true;

        protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
        {
            using var client = CreateClient();
            return await NativeHttp.GetAsync<JsonElement>(client, CompatiblePath("models"), _ => { }, ct);
        }
    }

    private sealed class SEALION(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleChatEmbeddingProvider(clients, credentials, "sealion", "")
    {
        protected override ModelPricing? Pricing(JsonElement model)
            => ProviderPrices.ReadPair(Property(model, "pricing"), "input", "output");

        protected override void PrepareCompatibleRequest(ChatCompletionOptions request)
        {
            base.PrepareCompatibleRequest(request);
            if (request.Tools?.Any() == false) request.Tools = null!;
        }
    }
    private sealed class APIyi(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleChatEmbeddingProvider(clients, credentials, "apiyi", "");
    private sealed class AiApiWorld(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleChatEmbeddingProvider(clients, credentials, "aiapiworld", "");
    private sealed class LexiCo(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleChatProvider(clients, credentials, "lexico"), INativeChatOptionsProvider
    {
        public bool UsesScopedChatOptions => true;
        protected override bool AcceptChatOptionEnvelopes => true;
        protected override string ReadModelType(JsonElement model) => base.ReadModelType(model) ?? "language";
    }

    private sealed class Mia21(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleChatProvider(clients, credentials, "mia21"), INativeChatOptionsProvider
    {
        public bool UsesScopedChatOptions => true;
        protected override bool AcceptChatOptionEnvelopes => true;
        protected override string ReadModelType(JsonElement model) => base.ReadModelType(model) ?? "language";
        protected override Action<HttpRequestHeaders> ChatAuth() => KeyHeader(ApiKey());

        protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
        {
            using var client = CreateClient();
            return await NativeHttp.GetAsync<JsonElement>(client, CompatiblePath("models"), KeyHeader(key), ct);
        }

        protected override void PrepareCompatibleRequest(ChatCompletionOptions request)
        {
            base.PrepareCompatibleRequest(request);
            foreach (var message in request.Messages)
                if (message.Content is { Kind: ChatMessageContentKind.Parts, Parts: { } parts }
                    && parts.All(part => part is ChatMessageTextPart { AdditionalProperties: null or { Count: 0 } }))
                    message.Content = ChatMessageContentExtensions.ToText(message.Content)!;
        }

        private static Action<HttpRequestHeaders> KeyHeader(string key) => headers => headers.Add("X-API-Key", key);
    }

    private sealed class AndyAPI(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleChatProvider(clients, credentials, "andyapi"), INativeChatOptionsProvider
    {
        protected override bool HasPublicCatalog => true;
        protected override Action<HttpRequestHeaders> ChatAuth()
            => ConfiguredApiKey() is { } key && !string.IsNullOrWhiteSpace(key) ? Bearer(key) : static _ => { };

        protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
        {
            using var client = CreateClient();
            return await NativeHttp.GetAsync<JsonElement>(client, "models", static _ => { }, ct);
        }

        protected override void PrepareCompatibleRequest(ChatCompletionOptions request)
        {
            base.PrepareCompatibleRequest(request);
            foreach (var message in request.Messages)
                if (message.Content is { Kind: ChatMessageContentKind.Parts, Parts: { } parts }
                    && parts.All(part => part is ChatMessageTextPart))
                    message.Content = ChatMessageContentExtensions.ToText(message.Content)!;
        }
    }
    private sealed class ARWriter(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleChatProvider(clients, credentials, "arwriter"), INativeChatOptionsProvider;
    private sealed class AskCodi(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleChatProvider(clients, credentials, "askcodi"), INativeChatOptionsProvider;
    private sealed class DedalusLabs(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleChatProvider(clients, credentials, "dedaluslabs"), INativeChatOptionsProvider
    {
        public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
        {
            await foreach (var model in base.ListModelsAsync(ct))
            {
                if (model.Type == "model") model.Type = "language";
                yield return model;
            }
        }
    }
    private sealed class Cailos(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleChatProvider(clients, credentials, "cailos"), INativeChatOptionsProvider;
    private sealed class Unbound(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleChatProvider(clients, credentials, "unbound"), INativeChatOptionsProvider
    {
        protected override bool AcceptChatOptionEnvelopes => true;
    }
    private sealed class RunAPI(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleChatProvider(clients, credentials, "runapi"), INativeChatOptionsProvider
    {
        protected override bool AcceptChatOptionEnvelopes => true;
    }
    private sealed class PublicAI(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleChatProvider(clients, credentials, "publicai"), INativeChatOptionsProvider
    {
        protected override bool AcceptChatOptionEnvelopes => true;
        protected override ModelPricing? Pricing(JsonElement model)
            => ProviderPrices.ReadPair(Property(model, "pricing"), "input", "output");
    }
    private sealed class Brainiall(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleChatProvider(clients, credentials, "brainiall"), INativeChatOptionsProvider;
    private sealed class Clod(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleChatProvider(clients, credentials, "clod"), INativeChatOptionsProvider;
    private sealed class ChatQT(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleChatProvider(clients, credentials, "chatqt"), INativeChatOptionsProvider
    {
        protected override ModelPricing? Pricing(JsonElement model)
            => ProviderPrices.ReadPair(Property(model, "pricing"), "prompt", "completion");
    }
    private sealed class Nvidia(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleChatEmbeddingProvider(clients, credentials, "nvidia", ""), INativeChatOptionsProvider
    {
        public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
        {
            // Keep catalog discovery opt-in, as for other Streaik providers. NVIDIA's catalog is public upstream.
            if (string.IsNullOrWhiteSpace(ConfiguredApiKey())) yield break;
            using var client = CreateClient();
            var catalog = await NativeHttp.GetAsync<JsonElement>(client, CompatiblePath("models"), static _ => { }, ct);
            foreach (var item in Array(Property(catalog, "data"))
                .Where(item => !string.IsNullOrWhiteSpace(String(item, "id")))
                .DistinctBy(item => String(item, "id"))
                .OrderByDescending(item => ProviderModelJson.ReadCreated(item)))
            {
                var model = String(item, "id")!;
                yield return new Model { Id = model, Name = String(item, "display_name") ?? String(item, "name") ?? model,
                    Type = ModelType(item), OwnedBy = String(item, "owned_by") ?? "NVIDIA", Created = ProviderModelJson.ReadCreated(item),
                    Description = String(item, "description") };
            }
        }

        private static string ModelType(JsonElement item)
        {
            var id = String(item, "id") ?? "";
            var description = String(item, "description") ?? "";
            if (id.Contains("rerank", StringComparison.OrdinalIgnoreCase)
                || description.Contains("rank passages", StringComparison.OrdinalIgnoreCase)
                || description.Contains("rerank", StringComparison.OrdinalIgnoreCase)) return "reranking";
            if (id.Contains("embed", StringComparison.OrdinalIgnoreCase)
                || description.Contains("embedding vector", StringComparison.OrdinalIgnoreCase)
                || description.Contains("embedd", StringComparison.OrdinalIgnoreCase)) return "embedding";
            return "language";
        }
    }
    private sealed class Foureverland(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleChatProvider(clients, credentials, "foureverland"), INativeChatOptionsProvider
    {
        protected override bool AcceptChatOptionEnvelopes => true;

        // 4EVERLAND's prompt and completion prices are already per token.
        protected override ModelPricing? Pricing(JsonElement model)
            => ProviderPrices.ReadPair(Property(model, "pricing"), "prompt", "completion");
    }

    private sealed class GetGoAPI(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleChatProvider(clients, credentials, "getgoapi"), INativeChatOptionsProvider
    {
        protected override bool AcceptChatOptionEnvelopes => true;
    }

    private sealed class ArkRoute(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleChatProvider(clients, credentials, "arkroute"), INativeChatOptionsProvider;
    private sealed class CloudRift(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleChatProvider(clients, credentials, "cloudrift"), INativeChatOptionsProvider;
    private sealed class LegionEdge(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleChatProvider(clients, credentials, "legionedge"), INativeChatOptionsProvider
    {
        protected override string ReadModelType(JsonElement model)
            => base.ReadModelType(model) is { } type && type != "model" ? type : "language";
    }
    private sealed class Chutes(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleChatProvider(clients, credentials, "chutes"), INativeChatOptionsProvider;
    private sealed class CheapGrok(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleChatProvider(clients, credentials, "cheapgrok"), INativeChatOptionsProvider
    {
        protected override bool HasPublicCatalog => true;

        protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
        {
            using var client = CreateClient();
            return await NativeHttp.GetAsync<JsonElement>(client, "models", static _ => { }, ct);
        }
    }
    private sealed class Dandolo(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleChatProvider(clients, credentials, "dandolo"), INativeChatOptionsProvider;
    private sealed class BlockRun(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleChatProvider(clients, credentials, "blockrun"), INativeChatOptionsProvider
    {
        // The upstream catalog is public; keep it opt-in locally and do not send the inference key.
        protected override async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
        {
            using var client = CreateClient();
            return await NativeHttp.GetAsync<JsonElement>(client, "models", static _ => { }, ct);
        }

        protected override ModelPricing? Pricing(JsonElement model)
        {
            if (ProviderPrices.ReadPair(Property(model, "pricing"), "input", "output") is not { } price) return null;
            price.Input /= 1_000_000m;
            price.Output /= 1_000_000m;
            return price;
        }
    }
    private sealed class Solheim(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleChatProvider(clients, credentials, "solheim"), INativeChatOptionsProvider
    {
        public override IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct)
            => StaticModelListing.ListAsync(ProviderId, ConfiguredApiKey(), ct);
    }
    private sealed class EZOLabs(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleChatProvider(clients, credentials, "ezolabs"), INativeChatOptionsProvider
    {
        public override IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct)
            => StaticModelListing.ListAsync(ProviderId, ConfiguredApiKey(), ct);
    }
    private sealed class Deepbricks(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleChatProvider(clients, credentials, "deepbricks"), INativeChatOptionsProvider
    {
        public override IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct)
            => StaticModelListing.ListAsync(ProviderId, ConfiguredApiKey(), ct);
    }
    private sealed class ASIOne(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleChatProvider(clients, credentials, "asione"), INativeChatOptionsProvider
    {
        public override IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct)
            => StaticModelListing.ListAsync(ProviderId, ConfiguredApiKey(), ct);
    }
    private sealed class Avian(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleChatProvider(clients, credentials, "avian"), INativeChatOptionsProvider
    {
        public override IAsyncEnumerable<Model> ListModelsAsync(CancellationToken ct)
            => StaticModelListing.ListAsync(ProviderId, ConfiguredApiKey(), ct);
    }
    private sealed class Crusoe(IHttpClientFactory clients, IProviderCredentials credentials)
        : CompatibleChatProvider(clients, credentials, "crusoe"), INativeChatOptionsProvider
    {
        protected override void PrepareCompatibleRequest(ChatCompletionOptions request)
        {
            request.Store = null;
            if (request.Tools?.Any() == false) request.Tools = null!;
        }

        protected override ModelPricing? Pricing(JsonElement model)
        {
            var pricing = Property(model, "pricing");
            if (ProviderPrices.ReadPair(pricing, "prompt", "completion") is not { } price) return null;
            price.Input /= 1_000_000m;
            price.Output /= 1_000_000m;
            if (ProviderPrices.TokenPrice(Property(pricing, "input_cache_reads")) is >= 0 and var cacheRead)
                price.InputCacheRead = cacheRead / 1_000_000m;
            return price;
        }
    }

}

internal abstract class CompatibleTextProvider(IHttpClientFactory clients, IProviderCredentials credentials, string id, string messagesPath, string prefix = "",
    bool nativeOptionEnvelopes = false, Func<JsonElement, string?>? errorCode = null, bool messagesApiKeyOnly = false)
    : CompatibleChatProvider(clients, credentials, id, prefix, errorCode), IResponsesProvider, IMessagesProvider, INativeChatOptionsProvider
{
    private readonly BearerTextEndpoints _text = new(clients, credentials, id, prefix: prefix, defaultAnthropicVersion: "2023-06-01", messagesPath: messagesPath,
        providerOptionsEnvelope: nativeOptionEnvelopes, legacyMetadata: nativeOptionEnvelopes, errorCode: errorCode, messagesApiKeyOnly: messagesApiKeyOnly);

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.StreamResponseAsync(request, headers, ct);

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => _text.StreamMessageAsync(request, headers, ct);
}

internal abstract class CompatibleChatProvider(IHttpClientFactory clients, IProviderCredentials credentials, string id, string chatPrefix = "",
    Func<JsonElement, string?>? errorCode = null)
    : IChatCompletionsProvider, IModelListingProvider
{
    protected HttpClient CreateClient(string? name = null) => clients.CreateClient(name ?? id);
    protected string ApiKey() => RequiredKey(credentials, id);
    protected string? ConfiguredApiKey() => credentials.GetApiKey(id);
    protected string ProviderId => id;
    protected string? OptionalApiKey() => credentials.GetApiKey(id);
    protected string CompatiblePath(string endpoint) => chatPrefix + endpoint;
    protected virtual string ChatEndpointPath => CompatiblePath("chat/completions");
    protected virtual string ChatEndpointFor(string model) => ChatEndpointPath;
    protected virtual Task<string> ResolveChatEndpointAsync(ChatCompletionOptions request, CancellationToken ct)
        => Task.FromResult(ChatEndpointFor(request.Model));
    protected virtual bool HasPublicCatalog => false;
    protected virtual Action<object, HttpResponseMessage>? ObserveTextResponse => null;

    public virtual async Task<ChatCompletion> CompleteChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        var auth = ChatAuth();
        using var client = CreateClient();
        PrepareCompatibleRequest(request);
        var endpoint = await ResolveChatEndpointAsync(request, ct);
        return await NativeHttp.PostAsync<object, ChatCompletion>(client, endpoint, BuildCompatiblePayload(request, false), auth, headers, Json, ct,
            observe: ObserveTextResponse, errorCode: errorCode);
    }

    public virtual async IAsyncEnumerable<ChatCompletionUpdate> StreamChatAsync(ChatCompletionOptions request, IReadOnlyDictionary<string, string> headers,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var auth = ChatAuth();
        using var client = CreateClient();
        PrepareCompatibleRequest(request);
        var endpoint = await ResolveChatEndpointAsync(request, ct);
        await foreach (var part in NativeHttp.StreamAsync<object, ChatCompletionUpdate>(client, endpoint, BuildCompatiblePayload(request, true), auth, headers, Json, _ => false, ct,
            observe: ObserveTextResponse, errorCode: errorCode))
            yield return part;
    }

    protected virtual bool AcceptChatOptionEnvelopes => false;

    protected virtual object BuildCompatiblePayload(ChatCompletionOptions request, bool stream)
        => AcceptChatOptionEnvelopes ? NativeOptionsPayload.Build(request, id, Json, stream, mediaOptions: true, legacyMetadata: true)
            : this is INativeChatOptionsProvider && request.AdditionalProperties?.ContainsKey(id) == true
            ? NativeOptionsPayload.Build(request, id, Json, stream) : request;

    public virtual async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var key = credentials.GetApiKey(id);
        if (string.IsNullOrWhiteSpace(key) && !HasPublicCatalog) yield break;
        var result = await FetchModelsAsync(key ?? "", ct);
        // Together uses a bare array; the others use the OpenAI-style data envelope.
        foreach (var item in Array(result.ValueKind == JsonValueKind.Array ? result : Property(result, "data")))
        {
            if (String(item, "id") is not { Length: > 0 } model || !IsModelAvailable(item)) continue;
            if (id == "google")
            {
                // Return the native ID; the gateway adds its own routing prefix.
                if (model.StartsWith("models/", StringComparison.Ordinal)) model = model[7..];
                if (model.StartsWith("google/", StringComparison.Ordinal)) model = model[7..];
                if (model.Length == 0) continue;
            }
            var spaceXsi = id == SpaceXSIProvider.Id;
            var live = id == "google" && GoogleGeminiProvider.IsLiveModel(model)
                || spaceXsi && model == SpaceXSIProvider.RealtimeModel;
            foreach (var type in spaceXsi && live ? ["audio"] : ReadModelTypes(item))
                yield return new Model { Id = model, Name = String(item, "display_name") ?? String(item, "name") ?? model,
                Type = type ?? (live ? "audio" : "model"), OwnedBy = spaceXsi ? id : String(item, "owned_by") ?? String(item, "organization") ?? id,
                Description = ReadModelDescription(item), Created = ProviderModelJson.ReadCreated(item),
                Tags = live ? ["realtime"] : null,
                MaxTokens = ReadMaxTokens(item),
                ContextWindow = ReadContextWindow(item),
                Pricing = Pricing(item) };
        }
    }

    protected virtual async Task<JsonElement> FetchModelsAsync(string key, CancellationToken ct)
    {
        using var client = CreateClient();
        return await NativeHttp.GetAsync<JsonElement>(client, CompatiblePath("models"), Bearer(key), ct);
    }

    protected virtual void PrepareCompatibleRequest(ChatCompletionOptions request)
    {
        if (request.Store == false) request.Store = null; // These endpoints do not define OpenAI's store flag.
    }

    protected virtual bool IsModelAvailable(JsonElement model) => Property(model, "active").ValueKind != JsonValueKind.False;
    protected virtual ModelPricing? Pricing(JsonElement model) => null;
    protected virtual string? ReadModelDescription(JsonElement model) => String(model, "description");
    protected virtual string? ReadModelType(JsonElement model) => String(model, "type");
    protected virtual IEnumerable<string?> ReadModelTypes(JsonElement model) => [ReadModelType(model)];
    protected virtual int? ReadContextWindow(JsonElement model)
    {
        var context = Property(model, "context_length");
        if (context.ValueKind != JsonValueKind.Number) context = Property(model, "context_window");
        return context.ValueKind == JsonValueKind.Number && context.TryGetInt32(out var size) ? size : null;
    }
    protected virtual int? ReadMaxTokens(JsonElement model)
        => Property(model, "max_tokens") is { ValueKind: JsonValueKind.Number } max && max.TryGetInt32(out var tokens) ? tokens : null;
    protected virtual Action<HttpRequestHeaders> ChatAuth() => Bearer(ApiKey());
    protected static Action<HttpRequestHeaders> Bearer(string key) => headers => headers.Authorization = new("Bearer", key);
}
