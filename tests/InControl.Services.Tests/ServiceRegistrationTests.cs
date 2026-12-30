using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using InControl.Core.Compute;
using InControl.Core.Configuration;
using InControl.Core.Storage;
using InControl.Services.Extensions;
using InControl.Services.Storage;
using InControl.Services.Voice;
using Xunit;

namespace InControl.Services.Tests;

public class ServiceRegistrationTests
{
    [Theory]
    [InlineData("http://localhost:11434", "http://127.0.0.1:11434")]
    [InlineData("", "http://127.0.0.1:11434")]
    [InlineData("http://127.0.0.1:11500", "http://127.0.0.1:11500")]
    public void ComputeSession_StartsOnTheNumericLoopbackAddress(string configured, string expected)
    {
        var services = new ServiceCollection();
        services.AddApplicationServices();
        var descriptor = services.Single(d => d.ServiceType == typeof(ComputeSession));

        var provider = new Mock<IServiceProvider>();
        provider.Setup(p => p.GetService(typeof(IOptions<OllamaOptions>)))
            .Returns(Options.Create(new OllamaOptions { BaseUrl = configured }));
        provider.Setup(p => p.GetService(typeof(ISshSessionFactory))).Returns(new Mock<ISshSessionFactory>().Object);
        provider.Setup(p => p.GetService(typeof(ITcpProbe))).Returns(new Mock<ITcpProbe>().Object);
        provider.Setup(p => p.GetService(typeof(IOllamaReadyProbe))).Returns(new Mock<IOllamaReadyProbe>().Object);

        var session = (ComputeSession)descriptor.ImplementationFactory!(provider.Object);

        session.BaseUrl.Should().Be(expected);
    }

    [Fact]
    public void AddApplicationServices_RegistersDpapiDataProtectorSingleton()
    {
        var services = new ServiceCollection();
        services.AddApplicationServices();

        var descriptor = services.SingleOrDefault(d => d.ServiceType == typeof(IDataProtector));
        descriptor.Should().NotBeNull();
        descriptor!.Lifetime.Should().Be(ServiceLifetime.Singleton);
        descriptor.ImplementationType.Should().Be(typeof(DpapiAesGcmDataProtector));
    }

    [Fact]
    public async Task AddApplicationServices_AndAddVoiceServices_WireOfflineGateAndFallbackVoice()
    {
        var services = new ServiceCollection();
        services.AddApplicationServices();
        services.AddVoiceServices();

        var computeDescriptor = services.Single(d => d.ServiceType == typeof(ComputeSession));
        var provider = new Mock<IServiceProvider>();
        provider.Setup(p => p.GetService(typeof(IOptions<OllamaOptions>)))
            .Returns(Options.Create(new OllamaOptions()));
        provider.Setup(p => p.GetService(typeof(IOptions<VoiceOptions>)))
            .Returns(Options.Create(new VoiceOptions()));
        provider.Setup(p => p.GetService(typeof(ISshSessionFactory))).Returns(new Mock<ISshSessionFactory>().Object);
        provider.Setup(p => p.GetService(typeof(ITcpProbe))).Returns(new Mock<ITcpProbe>().Object);
        provider.Setup(p => p.GetService(typeof(IOllamaReadyProbe))).Returns(new Mock<IOllamaReadyProbe>().Object);
        provider.Setup(p => p.GetService(typeof(IAudioPlayer))).Returns(new Mock<IAudioPlayer>().Object);
        provider.Setup(p => p.GetService(typeof(ILogger<InControl.Services.Web.WebTools>)))
            .Returns(NullLogger<InControl.Services.Web.WebTools>.Instance);
        provider.Setup(p => p.GetService(typeof(ILogger<KokoroVoiceService>)))
            .Returns(NullLogger<KokoroVoiceService>.Instance);
        provider.Setup(p => p.GetService(typeof(ILogger<FallbackVoiceService>)))
            .Returns(NullLogger<FallbackVoiceService>.Instance);

        await using var compute = (ComputeSession)computeDescriptor.ImplementationFactory!(provider.Object);
        provider.Setup(p => p.GetService(typeof(ComputeSession))).Returns(compute);
        await compute.SetOfflineAsync(true);

        var offlineHandlerDescriptor = services.Single(d => d.ServiceType == typeof(OfflineHttpMessageHandler));
        using var offlineHandler = (OfflineHttpMessageHandler)offlineHandlerDescriptor.ImplementationFactory!(provider.Object);
        provider.Setup(p => p.GetService(typeof(OfflineHttpMessageHandler))).Returns(offlineHandler);

        using var http = new HttpClient(offlineHandler, disposeHandler: false);
        var act = async () => await http.GetAsync("https://rest.runpod.io/v1/pods");
        await act.Should().ThrowAsync<OfflineModeException>();

        var webToolsDescriptor = services.Single(d => d.ServiceType == typeof(InControl.Services.Web.WebTools));
        using var webTools = (InControl.Services.Web.WebTools)webToolsDescriptor.ImplementationFactory!(provider.Object);
        (await webTools.SearchAsTextAsync("test", CancellationToken.None)).Should().Contain("Offline mode");

        var runPodDescriptor = services.Single(d => d.ServiceType == typeof(IRunPodPods));
        var runPod = (IRunPodPods)runPodDescriptor.ImplementationFactory!(provider.Object);
        runPod.Should().BeOfType<RunPodPodClient>();

        var kokoroDescriptor = services.Single(d => d.ServiceType == typeof(KokoroVoiceService));
        using var kokoro = (KokoroVoiceService)kokoroDescriptor.ImplementationFactory!(provider.Object);
        provider.Setup(p => p.GetService(typeof(KokoroVoiceService))).Returns(kokoro);

        var nullVoice = new NullVoiceService();
        provider.Setup(p => p.GetService(typeof(NullVoiceService))).Returns(nullVoice);

        var voiceDescriptor = services.Single(d => d.ServiceType == typeof(IVoiceService));
        var voice = (IVoiceService)voiceDescriptor.ImplementationFactory!(provider.Object);
        voice.Should().BeOfType<FallbackVoiceService>();
    }
}
