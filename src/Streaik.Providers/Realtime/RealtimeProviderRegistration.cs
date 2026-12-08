using Microsoft.Extensions.DependencyInjection;

namespace Streaik.Providers;

public static class RealtimeProviderServiceCollectionExtensions
{
    public static IServiceCollection AddAgentPhone(this IServiceCollection services)
        => Add<AgentPhoneRealtimeProvider>(services, "agentphone", "https://api.agentphone.ai/");

    public static IServiceCollection AddDeepL(this IServiceCollection services)
        => Add<DeepLRealtimeProvider>(services, "deepl", "https://api.deepl.com/");

    public static IServiceCollection AddInworld(this IServiceCollection services)
        => Add<InworldRealtimeProvider>(services, "inworld", "https://api.inworld.ai/");

    public static IServiceCollection AddNapster(this IServiceCollection services)
        => Add<NapsterRealtimeProvider>(services, "napster", "https://companion-api.napster.com/");

    public static IServiceCollection AddNiaVoice(this IServiceCollection services)
        => Add<NiaVoiceRealtimeProvider>(services, "niavoice", "https://niavoices.com/");

    public static IServiceCollection AddOpperAI(this IServiceCollection services)
        => Add<OpperAIRealtimeProvider>(services, "opperai", "https://api.opper.ai/");

    public static IServiceCollection AddPalabraAI(this IServiceCollection services)
        => Add<PalabraAIRealtimeProvider>(services, "palabraai", "https://api.palabra.ai/");

    public static IServiceCollection AddSpeakAI(this IServiceCollection services)
        => Add<SpeakAIRealtimeProvider>(services, "speakai", "https://api.speakai.co/v1/");

    public static IServiceCollection AddXpectrum(this IServiceCollection services)
        => Add<XpectrumRealtimeProvider>(services, "xpectrum", "https://cloud.xpectrum.dev/v1/");

    private static IServiceCollection Add<T>(IServiceCollection services, string id, string address) where T : class
    {
        ProviderServiceCollectionExtensions.AddClient(services, id, address);
        return services.AddProvider<T>(id);
    }
}
