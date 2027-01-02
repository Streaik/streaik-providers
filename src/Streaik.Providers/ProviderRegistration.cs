using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Streaik.Providers;

public sealed record ProviderRegistration(string Id, IReadOnlyList<string> AdditionalHeaders);

// Only hosts with explicitly scoped credentials may call independently provisioned services.
internal interface IModelCredentials : IProviderCredentials
{
    string? GetModelKey(string provider, string model);
}

/// <summary>Caller-supplied endpoint settings. Registered only by HeaderAuth hosts.</summary>
public interface IProviderRequestSettings
{
    string Require(string providerId, string field);
}

public static class ProviderServiceCollectionExtensions
{
    public static IServiceCollection AddProvider<T>(this IServiceCollection services, string id, params string[] additionalHeaders) where T : class
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (!id.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-' or '_'))
            throw new ArgumentException("Provider IDs must be lowercase URL segments.", nameof(id));
        if (services.Any(s => s.ServiceType == typeof(ProviderRegistration)
            && s.ImplementationInstance is ProviderRegistration registration && registration.Id == id))
            throw new InvalidOperationException($"Provider '{id}' is already registered.");

        var registration = new ProviderRegistration(id, Array.AsReadOnly(additionalHeaders.ToArray()));
        services.AddSingleton(registration);
        services.AddKeyedSingleton(id, registration);
        services.TryAddScoped<T>();
        Register<IModelListingProvider>();
        Register<IHostAuthenticatedModelProvider>();
        Register<IChatCompletionsProvider>();
        Register<IChatBridgeProvider>();
        Register<INativeChatOptionsProvider>();
        Register<IResponsesProvider>();
        Register<IMessagesProvider>();
        Register<IDecisionsProvider>();
        Register<IImageProvider>();
        Register<IImageModelRoutingProvider>();
        Register<IStreamingImagesProvider>();
        Register<IVideoProvider>();
        Register<ISpeechProvider>();
        Register<INativeAudioSpeechProvider>();
        Register<IStreamingSpeechProvider>();
        Register<IStreamingSpeechEventsProvider>();
        Register<IChatAudioRoutingProvider>();
        Register<ITranscriptionProvider>();
        Register<IStreamingTranscriptionProvider>();
        Register<INativeAudioTranscriptionProvider>();
        Register<IRawAudioTranscriptionProvider>();
        Register<IRealtimeTokenProvider>();
        Register<IRealtimeSessionProvider>();
        Register<IOpenAIRealtimeProvider>();
        Register<IOpenAILiveSessionProvider>();
        Register<IEmbeddingsProvider>();
        Register<IEmbeddingMetadataProvider>();
        Register<IRerankingProvider>();
        Register<IContainerFilesProvider>();
        Register<IGeneratedFilesProvider>();
        Register<ISkillReadProvider>();
        Register<ISkillUploadProvider>();
        Register<ISkillLifecycleProvider>();
        Register<ISkillManagementProvider>();
        Register<ISkillArchiveManagementProvider>();
        Register<IHostAuthenticatedSkillProvider>();
        Register<ILocalFixtureProvider>();
        return services;

        void Register<TCapability>() where TCapability : class
        {
            if (typeof(TCapability).IsAssignableFrom(typeof(T)))
                services.AddKeyedScoped<TCapability>(id, (sp, _) => (TCapability)(object)sp.GetRequiredService<T>());
        }
    }

    internal static void AddClient(IServiceCollection services, string id, string address)
        => AddClient(services, id, (_, client) => client.BaseAddress = new Uri(address));

    // This is read while constructing an HttpClient, never while creating its pooled handler.
    internal static string? RequestSetting(this IServiceProvider services, string id, string field)
        => services.GetService<IProviderRequestSettings>()?.Require(id, field);

    internal static void AddClient(IServiceCollection services, string id, Action<IServiceProvider, HttpClient> configure)
    {
        services.TryAddScoped<IProviderCredentials, ConfigurationProviderCredentials>();
        services.AddHttpClient(id, configure)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false });
    }

    private sealed class ConfigurationProviderCredentials(IConfiguration configuration) : IModelCredentials
    {
        public string? GetModelKey(string provider, string model) => configuration[$"Providers:{provider}:Models:{model}:ApiKey"];

        public string? GetApiKey(string providerId) => configuration[$"Providers:{providerId}:ApiKey"]
            ?? configuration[providerId switch
            {
                SystemOne.SystemOneProvider.Id => "SYSTEM_ONE_API_KEY",
                GPUtwProvider.Id => "GPUTW_MODEL_KEY", // GPUTW_API_KEY controls infrastructure, not inference.
                _ => $"{providerId.ToUpperInvariant()}_API_KEY"
            }]
            ?? (providerId switch
            {
                SystemOneModels.SystemOneModelsProvider.Id => configuration["SYSTEMONE_API_KEY"],
                LaunchablesProvider.Id => configuration["LAUNCHABLES_API_TOKEN"],
                WebvinesProvider.Id => configuration["WEBVINES_AI_KEY"],
                SiemaAIProvider.Id => configuration["SIEMA_API_KEY"],
                GeluAIProvider.Id => configuration["GELU_API_KEY"],
                LLMKiwiProvider.Id => configuration["LLM_KIWI_API_KEY"],
                HostinUzProvider.Id => configuration["HZV_KEY"],
                SawtakArabiProvider.Id => configuration["SAWTAK_API_KEY"],
                GenZiAIProvider.Id => configuration["GENZI_API_KEY"],
                "broadrouter" => configuration["BROADNET_API_KEY"],
                "decisionsapi" => configuration["DECISIONS_API_KEY"],
                "ezolabs" => configuration["EZO_API_KEY"],
                "audiopodai" => configuration["AUDIOPOD_API_KEY"],
                SimularProvider.Id => configuration["SAI_API_KEY"],
                WaveTranscribeProvider.Id => configuration["WAVE_TRANSCRIBE_API_KEY"],
                TegeurinAIProvider.Id => configuration["TEGEURIN_API_KEY"],
                FaurInferProvider.Id => configuration["FAUR_API_KEY"],
                DataVaultProvider.Id => configuration["DV_API_KEY"],
                InferencePortAIProvider.Id => configuration["IP_API_KEY"],
                S2SpeechProvider.Id => configuration["AIVISION_API_KEY"],
                _ => null
            });
    }
}
