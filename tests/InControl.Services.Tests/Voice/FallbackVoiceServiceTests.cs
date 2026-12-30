using System.Net;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using InControl.Core.Compute;
using InControl.Core.Configuration;
using InControl.Services.Voice;
using InControl.Services.Web;
using Xunit;

namespace InControl.Services.Tests.Voice;

/// <summary>
/// Unit tests for FallbackVoiceService failover, NullVoiceService, and offline-mode HTTP gating
/// across KokoroVoiceService and WebTools.
/// </summary>
public sealed class FallbackVoiceServiceTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "voice-fallback-" + Guid.NewGuid().ToString("N"));

    public FallbackVoiceServiceTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void FallbackVoiceService_NullConstructorArguments_ThrowArgumentNullException()
    {
        var voice = new FakeVoiceService();
        var logger = NullLogger<FallbackVoiceService>.Instance;

        ((Action)(() => _ = new FallbackVoiceService(null!, voice, logger))).Should().Throw<ArgumentNullException>();
        ((Action)(() => _ = new FallbackVoiceService(voice, null!, logger))).Should().Throw<ArgumentNullException>();
        ((Action)(() => _ = new FallbackVoiceService(voice, voice, null!))).Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public async Task FallbackVoiceService_UsesPrimaryWhenConnected_AndBubblesEvents()
    {
        var primary = new FakeVoiceService { ConnectSucceeds = true, Voices = ["af_heart"] };
        var fallback = new FakeVoiceService { ConnectSucceeds = true, Voices = ["sapi_david"] };
        var service = new FallbackVoiceService(primary, fallback, NullLogger<FallbackVoiceService>.Instance);

        var states = new List<VoiceConnectionState>();
        var started = 0;
        var stopped = 0;
        service.ConnectionStateChanged += (_, s) => states.Add(s);
        service.SpeakingStarted += (_, _) => started++;
        service.SpeakingStopped += (_, _) => stopped++;

        await service.ConnectAsync();

        service.ConnectionState.Should().Be(VoiceConnectionState.Connected);
        service.AvailableVoices.Should().Equal("af_heart");
        fallback.ConnectCalls.Should().Be(0);

        await service.SpeakAsync("hello world", "af_heart");

        primary.SpokenTexts.Should().Equal("hello world");
        fallback.SpokenTexts.Should().BeEmpty();
        started.Should().BeGreaterThan(0);
        stopped.Should().BeGreaterThan(0);
        states.Should().Contain(VoiceConnectionState.Connected);
    }

    [Fact]
    public async Task FallbackVoiceService_FallsBackWhenPrimaryCannotConnect()
    {
        var primary = new FakeVoiceService { ConnectSucceeds = false };
        var fallback = new FakeVoiceService { ConnectSucceeds = true, Voices = ["fallback_voice"] };
        var service = new FallbackVoiceService(primary, fallback, NullLogger<FallbackVoiceService>.Instance);

        await service.SpeakAsync("offline fallback speech");

        primary.ConnectCalls.Should().Be(1);
        fallback.ConnectCalls.Should().Be(1);
        service.ConnectionState.Should().Be(VoiceConnectionState.Connected);
        service.AvailableVoices.Should().Equal("fallback_voice");
        fallback.SpokenTexts.Should().Equal("offline fallback speech");
    }

    [Fact]
    public async Task FallbackVoiceService_RuntimePrimaryFailure_StopsPrimaryAndSpeaksFallback()
    {
        var primary = new FakeVoiceService
        {
            ConnectSucceeds = true,
            SpeakException = new InvalidOperationException("onnx failed")
        };
        var fallback = new FakeVoiceService { ConnectSucceeds = true };
        var service = new FallbackVoiceService(primary, fallback, NullLogger<FallbackVoiceService>.Instance);

        await service.ConnectAsync();
        await service.SpeakAsync("recover with fallback");

        primary.StopCalls.Should().Be(1);
        fallback.SpokenTexts.Should().Equal("recover with fallback");
    }

    [Fact]
    public async Task FallbackVoiceService_Cancellation_DoesNotFallBack()
    {
        var primary = new FakeVoiceService
        {
            ConnectSucceeds = true,
            SpeakException = new OperationCanceledException()
        };
        var fallback = new FakeVoiceService { ConnectSucceeds = true };
        var service = new FallbackVoiceService(primary, fallback, NullLogger<FallbackVoiceService>.Instance);

        await service.ConnectAsync();
        var act = async () => await service.SpeakAsync("cancelled");

        await act.Should().ThrowAsync<OperationCanceledException>();
        fallback.SpokenTexts.Should().BeEmpty();
    }

    [Fact]
    public async Task FallbackVoiceService_StopSpeakingAsync_StopsBothEnginesEvenIfOneThrows()
    {
        var primary = new FakeVoiceService { StopThrows = true };
        var fallback = new FakeVoiceService();
        var service = new FallbackVoiceService(primary, fallback, NullLogger<FallbackVoiceService>.Instance);

        await service.StopSpeakingAsync();

        primary.StopCalls.Should().Be(1);
        fallback.StopCalls.Should().Be(1);
        service.IsSpeaking.Should().BeFalse();
    }

    [Fact]
    public async Task NullVoiceService_IsSafeCrossPlatformNoOp()
    {
        var nullVoice = new NullVoiceService();
        EventHandler<VoiceConnectionState> onState = (_, _) => { };
        EventHandler onSpeak = (_, _) => { };

        nullVoice.ConnectionStateChanged += onState;
        nullVoice.ConnectionStateChanged -= onState;
        nullVoice.SpeakingStarted += onSpeak;
        nullVoice.SpeakingStarted -= onSpeak;
        nullVoice.SpeakingStopped += onSpeak;
        nullVoice.SpeakingStopped -= onSpeak;

        await nullVoice.ConnectAsync();
        await nullVoice.SpeakAsync("test");
        await nullVoice.StopSpeakingAsync();

        nullVoice.ConnectionState.Should().Be(VoiceConnectionState.Disconnected);
        nullVoice.IsSpeaking.Should().BeFalse();
        nullVoice.AvailableVoices.Should().BeEmpty();
    }

    [Fact]
    public async Task KokoroVoiceService_OfflineMode_BlocksUncachedDownloadAndFallsBack_WhileAllowingCachedModel()
    {
        var httpCalls = 0;
        var handler = new ScriptedHttpHandler((_, _) =>
        {
            httpCalls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        var cachePath = Path.Combine(_tempDir, "kokoro.onnx");
        var options = new VoiceOptions { ExpectedSha256 = KokoroVoiceService.DefaultModelSha256 };

        using var kokoro = new KokoroVoiceService(
            Options.Create(options),
            new Mock<IAudioPlayer>().Object,
            NullLogger<KokoroVoiceService>.Instance,
            httpHandler: handler,
            cachePathOverride: cachePath,
            isOffline: () => true);

        // Uncached model in offline mode makes ZERO HTTP requests and throws OfflineModeException.
        var act = () => kokoro.EnsureModelFileAsync(options, CancellationToken.None);
        await act.Should().ThrowAsync<OfflineModeException>();
        httpCalls.Should().Be(0);

        // FallbackVoiceService falls back to the secondary local voice engine seamlessly.
        var fallback = new FakeVoiceService { ConnectSucceeds = true };
        var combined = new FallbackVoiceService(kokoro, fallback, NullLogger<FallbackVoiceService>.Instance);
        await combined.SpeakAsync("spoken offline");
        httpCalls.Should().Be(0);
        fallback.SpokenTexts.Should().Equal("spoken offline");

        // When cached locally, Kokoro loads the verified model in offline mode with zero HTTP requests.
        var payload = Encoding.UTF8.GetBytes("cached-offline-model");
        var digest = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        await File.WriteAllBytesAsync(cachePath, payload);

        var cachedOpts = new VoiceOptions { ExpectedSha256 = digest, MaxModelBytes = 1024 * 1024 };
        var resolved = await kokoro.EnsureModelFileAsync(cachedOpts, CancellationToken.None);
        resolved.Should().Be(Path.GetFullPath(cachePath));
        httpCalls.Should().Be(0);

        // Verify defense-in-depth CreateDownloadClient blocks non-loopback requests when offline and creates default client when null.
        using var publicOfflineKokoro = new KokoroVoiceService(
            Options.Create(options),
            new Mock<IAudioPlayer>().Object,
            NullLogger<KokoroVoiceService>.Instance,
            isOffline: () => true);
        using var offlineClient = publicOfflineKokoro.CreateDownloadClient(TimeSpan.FromSeconds(5));
        var downloadAct = async () => await offlineClient.GetAsync(KokoroVoiceService.ModelDownloadUrl);
        await downloadAct.Should().ThrowAsync<OfflineModeException>();

        using var defaultKokoro = new KokoroVoiceService(
            Options.Create(options),
            new Mock<IAudioPlayer>().Object,
            NullLogger<KokoroVoiceService>.Instance);
        using var defaultClient = defaultKokoro.CreateDownloadClient(TimeSpan.FromSeconds(5));
        defaultClient.Timeout.Should().Be(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task WebTools_OfflineMode_BlocksSearchAndReadWithZeroHttpCalls()
    {
        var httpCalls = 0;
        var handler = new ScriptedHttpHandler((_, _) =>
        {
            httpCalls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<html><body>ok</body></html>", Encoding.UTF8, "text/html")
            });
        });

        using var tools = new WebTools(
            NullLogger<WebTools>.Instance,
            handler,
            dnsResolver: (_, _) => Task.FromResult<IPAddress[]>([IPAddress.Parse("93.184.216.34")]),
            isOffline: () => true);

        var searchResult = await tools.SearchAsTextAsync("incontrol", CancellationToken.None);
        var pageResult = await tools.ReadPageAsync("https://example.com", CancellationToken.None);

        searchResult.Should().Contain("Offline mode");
        pageResult.Should().Contain("Offline mode");
        httpCalls.Should().Be(0);

        // Default isOffline=null constructs cleanly without blocking online use.
        using var defaultOnlineTools = new WebTools(NullLogger<WebTools>.Instance, isOffline: null);
        defaultOnlineTools.Should().NotBeNull();
    }

    private sealed class FakeVoiceService : IVoiceService
    {
        public bool ConnectSucceeds { get; set; }
        public Exception? SpeakException { get; set; }
        public bool StopThrows { get; set; }
        public int ConnectCalls { get; private set; }
        public int StopCalls { get; private set; }
        public List<string> SpokenTexts { get; } = [];
        public IReadOnlyList<string> Voices { get; set; } = [];

        public VoiceConnectionState ConnectionState { get; private set; } = VoiceConnectionState.Disconnected;
        public event EventHandler<VoiceConnectionState>? ConnectionStateChanged;
        public bool IsSpeaking { get; private set; }
        public event EventHandler? SpeakingStarted;
        public event EventHandler? SpeakingStopped;
        public IReadOnlyList<string> AvailableVoices => Voices;

        public Task ConnectAsync(CancellationToken ct = default)
        {
            ConnectCalls++;
            ConnectionState = ConnectSucceeds ? VoiceConnectionState.Connected : VoiceConnectionState.Error;
            ConnectionStateChanged?.Invoke(this, ConnectionState);
            return Task.CompletedTask;
        }

        public Task SpeakAsync(string text, string? voice = null, CancellationToken ct = default)
        {
            if (SpeakException is not null)
                throw SpeakException;

            IsSpeaking = true;
            SpeakingStarted?.Invoke(this, EventArgs.Empty);
            SpokenTexts.Add(text);
            IsSpeaking = false;
            SpeakingStopped?.Invoke(this, EventArgs.Empty);
            return Task.CompletedTask;
        }

        public Task StopSpeakingAsync(CancellationToken ct = default)
        {
            StopCalls++;
            if (StopThrows)
                throw new InvalidOperationException("stop error");
            return Task.CompletedTask;
        }
    }

    private sealed class ScriptedHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}
