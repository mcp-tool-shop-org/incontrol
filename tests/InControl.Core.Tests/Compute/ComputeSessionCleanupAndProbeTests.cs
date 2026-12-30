using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using InControl.Core.Compute;
using Xunit;

namespace InControl.Core.Tests.Compute;

/// <summary>
/// Regression tests for ComputeSession subprocess cleanup on cancellation/failure/Win32Exception,
/// LoopbackTcpProbe, HttpOllamaReadyProbe, and OfflineHttpMessageHandler.
/// </summary>
public sealed class ComputeSessionCleanupAndProbeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "compute-cleanup-" + Guid.NewGuid().ToString("N"));

    public ComputeSessionCleanupAndProbeTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private string CreateKeyFile()
    {
        var key = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".key");
        File.WriteAllText(key, "dummy-key");
        return key;
    }

    private static SshEndpoint Endpoint(string identity) => new()
    {
        DisplayName = "pod-test",
        User = "root",
        Host = "203.0.113.42",
        SshPort = 17432,
        IdentityFile = identity
    };

    #region ComputeSession cancellation, probe exception, Win32Exception, and exit disposal

    [Fact]
    public async Task ConnectAsync_CancelledDuringReadinessLoop_DisposesSshSessionExactlyOnce()
    {
        using var cts = new CancellationTokenSource();
        var sshSession = new CountingSshSession();
        var factory = new ScriptedFactory(_ => Task.FromResult<ISshSession>(sshSession));
        var probe = new ScriptedTcpProbe((_, _, ct) =>
        {
            cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(false);
        });
        var compute = new ComputeSession(
            "http://127.0.0.1:11434",
            factory,
            probe,
            _root,
            reservePort: () => 18080,
            connectTimeout: TimeSpan.FromSeconds(5),
            ready: new ScriptedReadyProbe((_, _) => Task.FromResult<string?>("0.35.0")));

        var act = async () => await compute.ConnectAsync(Endpoint(CreateKeyFile()), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        sshSession.DisposeCount.Should().Be(1);
        compute.PromptsLeaveThisPc.Should().BeFalse();
    }

    [Fact]
    public async Task ConnectAsync_ProbeThrowsException_DisposesSshSessionExactlyOnce()
    {
        var sshSession = new CountingSshSession();
        var factory = new ScriptedFactory(_ => Task.FromResult<ISshSession>(sshSession));
        var probe = new ScriptedTcpProbe((_, _, _) => Task.FromResult(true));
        var ready = new ScriptedReadyProbe((_, _) => throw new InvalidOperationException("probe boom"));
        var compute = new ComputeSession(
            "http://127.0.0.1:11434",
            factory,
            probe,
            _root,
            reservePort: () => 18080,
            connectTimeout: TimeSpan.FromSeconds(5),
            ready: ready);

        var act = async () => await compute.ConnectAsync(Endpoint(CreateKeyFile()));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("probe boom");
        sshSession.DisposeCount.Should().Be(1);
        compute.PromptsLeaveThisPc.Should().BeFalse();
    }

    [Fact]
    public async Task ConnectAsync_MissingSshBinaryWin32Exception_ReturnsRedactedFailure()
    {
        var keyPath = CreateKeyFile();
        var factory = new ScriptedFactory(_ =>
            throw new Win32Exception(2, $"The system cannot find ssh for key {keyPath}"));
        var compute = new ComputeSession(
            "http://127.0.0.1:11434",
            factory,
            new ScriptedTcpProbe((_, _, _) => Task.FromResult(false)),
            _root,
            reservePort: () => 18080,
            connectTimeout: TimeSpan.FromMilliseconds(100),
            ready: new ScriptedReadyProbe((_, _) => Task.FromResult<string?>("0.35.0")));

        var result = await compute.ConnectAsync(Endpoint(keyPath));

        result.Connected.Should().BeFalse();
        result.Message.Should().NotContain(keyPath);
        result.Message.Should().Contain(ComputeNotice.IdentityRedaction);
        compute.PromptsLeaveThisPc.Should().BeFalse();
    }

    [Fact]
    public async Task OnSessionExited_WhenDisposeThrows_ObservesErrorWithoutUnobservedException()
    {
        var disposedAttempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sshSession = new CountingSshSession
        {
            OnDispose = () =>
            {
                disposedAttempted.TrySetResult();
                throw new InvalidOperationException("dispose failed");
            }
        };
        var factory = new ScriptedFactory(_ => Task.FromResult<ISshSession>(sshSession));
        var compute = new ComputeSession(
            "http://127.0.0.1:11434",
            factory,
            new ScriptedTcpProbe((_, _, _) => Task.FromResult(true)),
            _root,
            reservePort: () => 18080,
            connectTimeout: TimeSpan.FromSeconds(5),
            ready: new ScriptedReadyProbe((_, _) => Task.FromResult<string?>("0.35.0")));

        var connected = await compute.ConnectAsync(Endpoint(CreateKeyFile()));
        connected.Connected.Should().BeTrue();

        sshSession.RaiseExited();
        await disposedAttempted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        compute.PromptsLeaveThisPc.Should().BeFalse();
        compute.Notice.Should().Be(ComputeNotice.SshExited);
        sshSession.DisposeCount.Should().Be(1);
    }

    #endregion

    #region LoopbackTcpProbe

    [Fact]
    public async Task LoopbackTcpProbe_ReturnsTrueWhenListening_AndFalseWhenClosed()
    {
        var probe = new LoopbackTcpProbe();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        (await probe.CanConnectAsync("127.0.0.1", port, CancellationToken.None)).Should().BeTrue();

        listener.Stop();
        (await probe.CanConnectAsync("127.0.0.1", port, CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public async Task LoopbackTcpProbe_PropagatesCallerCancellation()
    {
        var probe = new LoopbackTcpProbe();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = async () => await probe.CanConnectAsync("127.0.0.1", 1, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    #endregion

    #region HttpOllamaReadyProbe

    [Fact]
    public async Task HttpOllamaReadyProbe_ReadsLoopbackVersion_RejectsRemote_AndPropagatesCancellation()
    {
        var calls = 0;
        var handler = new ScriptedHttpHandler((req, ct) =>
        {
            calls++;
            if (req.RequestUri!.AbsoluteUri.Contains("18081"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"version\":\"0.6.1\"}")
                });
            }

            if (req.RequestUri.AbsoluteUri.Contains("18082"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found));
            }

            if (req.RequestUri.AbsoluteUri.Contains("18083"))
            {
                throw new HttpRequestException("connection refused");
            }

            if (req.RequestUri.AbsoluteUri.Contains("18084"))
            {
                throw new TaskCanceledException("internal timeout");
            }

            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        using var probe = new HttpOllamaReadyProbe(handler);

        // Non-loopback host is rejected before any HTTP call.
        (await probe.VersionAsync("https://example.com", CancellationToken.None)).Should().BeNull();
        calls.Should().Be(0);

        // Loopback 200 returns parsed version.
        (await probe.VersionAsync("http://127.0.0.1:18081", CancellationToken.None)).Should().Be("0.6.1");

        // Non-200, HttpRequestException, and non-caller TaskCanceledException return null.
        (await probe.VersionAsync("http://127.0.0.1:18082", CancellationToken.None)).Should().BeNull();
        (await probe.VersionAsync("http://127.0.0.1:18083", CancellationToken.None)).Should().BeNull();
        (await probe.VersionAsync("http://127.0.0.1:18084", CancellationToken.None)).Should().BeNull();

        // Caller cancellation propagates as OperationCanceledException instead of swallowing into null.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var act = async () => await probe.VersionAsync("http://127.0.0.1:18085", cts.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    #endregion

    #region OfflineHttpMessageHandler

    [Fact]
    public async Task OfflineHttpMessageHandler_BlocksNonLoopbackWhenOffline_AndAllowsLoopbackAndOnline()
    {
        var isOffline = true;
        var innerCalls = 0;
        var inner = new ScriptedHttpHandler((_, _) =>
        {
            innerCalls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        using var handler = new OfflineHttpMessageHandler(() => isOffline, inner);
        using var client = new HttpClient(handler);

        // Non-loopback external requests fail immediately without touching inner handler.
        var externalAct = async () => await client.GetAsync("https://github.com/test");
        var ex = await externalAct.Should().ThrowAsync<OfflineModeException>();
        ex.Which.BlockedUri!.Host.Should().Be("github.com");
        innerCalls.Should().Be(0);

        // Loopback requests succeed even while offline.
        (await client.GetAsync("http://127.0.0.1:11434/api/version")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("http://localhost:11434/api/version")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("http://[::1]:11434/api/version")).StatusCode.Should().Be(HttpStatusCode.OK);
        innerCalls.Should().Be(3);

        // Going back online permits external requests.
        isOffline = false;
        (await client.GetAsync("https://ollama.com")).StatusCode.Should().Be(HttpStatusCode.OK);
        innerCalls.Should().Be(4);

        OfflineHttpMessageHandler.IsLoopbackRequest(null).Should().BeFalse();
        OfflineHttpMessageHandler.IsLoopbackRequest(new Uri("/relative", UriKind.Relative)).Should().BeFalse();
    }

    #endregion

    private sealed class CountingSshSession : ISshSession
    {
        public bool HasExited { get; set; }
        public string StandardError { get; set; } = string.Empty;
        public int DisposeCount { get; private set; }
        public Action? OnDispose { get; set; }

        public event EventHandler? Exited;

        public void RaiseExited() => Exited?.Invoke(this, EventArgs.Empty);

        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            OnDispose?.Invoke();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ScriptedFactory(Func<CancellationToken, Task<ISshSession>> open) : ISshSessionFactory
    {
        public Task<ISshSession> OpenAsync(SshEndpoint endpoint, int localPort, string configDirectory, CancellationToken cancellationToken) =>
            open(cancellationToken);
    }

    private sealed class ScriptedTcpProbe(Func<string, int, CancellationToken, Task<bool>> canConnect) : ITcpProbe
    {
        public Task<bool> CanConnectAsync(string host, int port, CancellationToken cancellationToken) =>
            canConnect(host, port, cancellationToken);
    }

    private sealed class ScriptedReadyProbe(Func<string, CancellationToken, Task<string?>> version) : IOllamaReadyProbe
    {
        public Task<string?> VersionAsync(string baseUrl, CancellationToken cancellationToken) =>
            version(baseUrl, cancellationToken);
    }

    private sealed class ScriptedHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}
