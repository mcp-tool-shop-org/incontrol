using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using InControl.Core.Compute;
using InControl.Core.Configuration;
using InControl.Core.Storage;
using InControl.Services.Chat;
using InControl.Services.Compute;
using InControl.Services.Interfaces;
using InControl.Services.Storage;
using InControl.Services.Voice;

namespace InControl.Services.Extensions;

/// <summary>
/// Extension methods for registering application services.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Adds application services to the DI container.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddApplicationServices(this IServiceCollection services)
    {
        services.AddSingleton<IFileStore, FileStore>();
        services.AddSingleton<IDataProtector, DpapiAesGcmDataProtector>();
        services.AddSingleton<IConversationStorage, JsonConversationStorage>();
        services.AddSingleton<IProjectLibrary, JsonProjectLibrary>();
        services.AddSingleton<ISessionMemory, JsonSessionMemory>();
        services.AddSingleton<IChatService, ChatService>();
        services.AddSingleton<OfflineHttpMessageHandler>(sp =>
            new OfflineHttpMessageHandler(
                () => sp.GetRequiredService<ComputeSession>().IsOffline,
                new HttpClientHandler { AllowAutoRedirect = false }));
        services.AddSingleton<Web.WebTools>(sp =>
            new Web.WebTools(
                sp.GetRequiredService<ILogger<Web.WebTools>>(),
                isOffline: () => sp.GetRequiredService<ComputeSession>().IsOffline));
        services.AddSingleton<ISettingsService, Configuration.JsonSettingsService>();
        services.AddSingleton<ITcpProbe, LoopbackTcpProbe>();
        services.AddSingleton<IOllamaReadyProbe, HttpOllamaReadyProbe>();
        services.AddSingleton<IRunPodPods>(sp =>
            new RunPodPodClient(handler: sp.GetRequiredService<OfflineHttpMessageHandler>()));
        services.AddSingleton<ISshSessionFactory, OpenSshSessionFactory>();
        services.AddSingleton(sp =>
        {
            var options = sp.GetRequiredService<IOptions<OllamaOptions>>().Value;
            return new ComputeSession(
                options.ResolveBaseUrl(),
                sp.GetRequiredService<ISshSessionFactory>(),
                sp.GetRequiredService<ITcpProbe>(),
                Path.Combine(DataPaths.AppDataRoot, "ssh"),
                ready: sp.GetRequiredService<IOllamaReadyProbe>());
        });
        services.AddSingleton<IOllamaEndpoint>(sp => sp.GetRequiredService<ComputeSession>());
        return services;
    }

    /// <summary>
    /// Adds voice synthesis services to the DI container.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddVoiceServices(this IServiceCollection services)
    {
        services.AddSingleton<KokoroVoiceService>(sp =>
        {
            var compute = sp.GetService<ComputeSession>();
            return new KokoroVoiceService(
                sp.GetRequiredService<IOptions<VoiceOptions>>(),
                sp.GetRequiredService<IAudioPlayer>(),
                sp.GetRequiredService<ILogger<KokoroVoiceService>>(),
                isOffline: compute is null ? null : () => compute.IsOffline);
        });

#if WINDOWS
        services.AddSingleton<WindowsVoiceService>();
        services.AddSingleton<IVoiceService>(sp => new FallbackVoiceService(
            sp.GetRequiredService<KokoroVoiceService>(),
            sp.GetRequiredService<WindowsVoiceService>(),
            sp.GetRequiredService<ILogger<FallbackVoiceService>>()));
#else
        services.AddSingleton<NullVoiceService>();
        services.AddSingleton<IVoiceService>(sp => new FallbackVoiceService(
            sp.GetRequiredService<KokoroVoiceService>(),
            sp.GetRequiredService<NullVoiceService>(),
            sp.GetRequiredService<ILogger<FallbackVoiceService>>()));
#endif
        return services;
    }
}
