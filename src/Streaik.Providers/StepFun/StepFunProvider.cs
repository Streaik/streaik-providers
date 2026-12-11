using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Streaik.Messages;
using Streaik.OpenAI.Models;
using Streaik.Responses;
using Streaik.Responses.Streaming;

namespace Streaik.Providers;

public static class StepFunProviderRegistration
{
    public static IServiceCollection AddStepFun(this IServiceCollection services)
    {
        ProviderServiceCollectionExtensions.AddClient(services, StepFunProvider.Id, "https://api.stepfun.ai/v1/");
        ProviderServiceCollectionExtensions.AddClient(services, StepFunProvider.SpeechClient, "https://api.stepfun.ai/v1/");
        return services.AddProvider<StepFunProvider>(StepFunProvider.Id, "anthropic-version", "anthropic-beta");
    }
}

internal sealed partial class StepFunProvider(IHttpClientFactory clients, IProviderCredentials credentials)
    : CompatibleChatProvider(clients, credentials, Id), IResponsesProvider, IMessagesProvider, INativeChatOptionsProvider,
      ISpeechProvider, IStreamingSpeechEventsProvider, ITranscriptionProvider, IStreamingTranscriptionProvider,
      IChatAudioRoutingProvider
{
    internal const string Id = "stepfun";
    internal const string SpeechClient = "stepfun-speech";
    private readonly BearerTextEndpoints text = new(clients, credentials, Id, defaultAnthropicVersion: "2023-06-01");

    public Task<ResponseResult> CreateResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateResponseAsync(request, headers, ct);

    public IAsyncEnumerable<ResponseStreamPart> StreamResponseAsync(ResponseRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamResponseAsync(request, headers, ct);

    public Task<MessagesResponse> CreateMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.CreateMessageAsync(request, headers, ct);

    public IAsyncEnumerable<MessageStreamPart> StreamMessageAsync(MessagesRequest request, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        => text.StreamMessageAsync(request, headers, ct);

    public bool IsSpeechModel(string model) => BaseModel(model).Contains("tts", StringComparison.OrdinalIgnoreCase);
    public bool IsTranscriptionModel(string model) => BaseModel(model).Contains("asr", StringComparison.OrdinalIgnoreCase);
    private static string BaseModel(string model) => model.Split('/', 2)[0];

    public override async IAsyncEnumerable<Model> ListModelsAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var model in base.ListModelsAsync(ct))
        {
            if (!seen.Add(model.Id)) continue;
            model.Type = IsSpeechModel(model.Id) ? "speech" : IsTranscriptionModel(model.Id) ? "transcription" : model.Type;
            yield return model;
            if (model.Id is not ("stepaudio-2.5-tts" or "step-tts-2")) continue;
            foreach (var voice in Voices)
                if (seen.Add($"{model.Id}/{voice}"))
                    yield return new() { Id = $"{model.Id}/{voice}", Name = $"{model.Name} - {voice}",
                        Type = "speech", OwnedBy = model.OwnedBy, Created = model.Created };
        }
    }

    private static readonly string[] Voices =
    [
        "vibrant-youth", "lively-girl", "soft-spoken-gentleman", "magnetic-voiced-male", "zixinnansheng",
        "elegantgentle-female", "livelybreezy-female", "wenrounansheng", "wenrougongzi", "yuanqinansheng",
        "jingdiannvsheng", "wenroushunv", "tianmeinvsheng", "qingchunshaonv", "cixingnansheng", "yuanqishaonv",
        "linjiajiejie", "zhengpaiqingnian", "qingniandaxuesheng", "boyinnansheng", "ruyananshi", "shenchennanyin",
        "qinqienvsheng", "wenrounvsheng", "jilingshaonv", "ruanmengnvsheng", "youyanvsheng", "lengyanyujie",
        "shuangkuaijiejie", "wenjingxuejie", "linjiameimei", "zhixingjiejie", "shuangkuainansheng", "ganliannvsheng",
        "qinhenvsheng", "huolinvsheng"
    ];
}
