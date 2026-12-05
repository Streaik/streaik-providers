using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Streaik.OpenAI.Models;

namespace Streaik.Providers.Azure;

public sealed class AzureSpeechOptions
{
    public string Region { get; set; } = "";
    public string ApiKey { get; set; } = "";
    public string DefaultLocale { get; set; } = "en-US";
    public string? DefaultVoice { get; set; }
}

public sealed class AzureTranslatorOptions
{
    public string? Region { get; set; }
    public string ApiKey { get; set; } = "";
}

public static class AzureRegistration
{
    public const string Id = "azure";

    // The host owns authentication, settings and the optional Blob client.
    public static IServiceCollection AddAzure(this IServiceCollection services, AzureSpeechOptions? speech,
        AzureTranslatorOptions? translator, IAzureSkillStore? skills)
    {
        if (speech is null && translator is null && skills is null) return services;
        services.AddProvider<AzureModelCatalog>(Id);
        if (speech is not null || translator is not null)
            services.AddHttpClient(Id, client => client.Timeout = TimeSpan.FromMinutes(3))
                .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
        if (speech is not null)
        {
            services.AddSingleton(speech);
            services.AddScoped<AzureSpeech>();
            services.AddKeyedScoped<ISpeechProvider>(Id, (sp, _) => sp.GetRequiredService<AzureSpeech>());
            services.AddKeyedScoped<ITranscriptionProvider>(Id, (sp, _) => sp.GetRequiredService<AzureSpeech>());
            services.AddKeyedScoped<IChatAudioRoutingProvider>(Id, (sp, _) => sp.GetRequiredService<AzureSpeech>());
        }
        if (translator is not null)
        {
            services.AddSingleton(translator);
            services.AddSingleton<AzureTranslator>();
            services.AddKeyedScoped<IChatCompletionsProvider>(Id, (sp, _) => sp.GetRequiredService<AzureTranslator>());
        }
        if (skills is not null)
        {
            services.AddSingleton(skills);
            services.AddScoped<AzureSkills>();
            services.AddKeyedScoped<ISkillReadProvider>(Id, (sp, _) => sp.GetRequiredService<AzureSkills>());
            services.AddKeyedScoped<ISkillLifecycleProvider>(Id, (sp, _) => sp.GetRequiredService<AzureSkills>());
            services.AddKeyedScoped<ISkillArchiveManagementProvider>(Id, (sp, _) => sp.GetRequiredService<AzureSkills>());
            services.AddKeyedScoped<IHostAuthenticatedSkillProvider>(Id, (sp, _) => sp.GetRequiredService<AzureSkills>());
        }
        return services;
    }
}

internal sealed class AzureModelCatalog(AzureSpeechOptions? speech = null, AzureTranslator? translator = null) : IHostAuthenticatedModelProvider
{
    public async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (speech is not null)
        {
            yield return new() { Id = AzureSpeech.SynthesisModel, Name = "Azure Speech Synthesis", Type = "speech", OwnedBy = AzureRegistration.Id };
            yield return new() { Id = AzureSpeech.TranscriptionModel, Name = "Azure Speech Transcription", Type = "transcription", OwnedBy = AzureRegistration.Id };
        }
        if (translator is not null)
            foreach (var language in await translator.ListLanguagesAsync(ct)) yield return language;
    }
}
