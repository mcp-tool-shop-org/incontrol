using System.ComponentModel;
using FluentAssertions;
using InControl.Core.Compute;
using InControl.Services.Compute;
using Xunit;

namespace InControl.Services.Tests.Compute;

/// <summary>
/// Automated subprocess lifecycle tests for OpenSshSessionFactory using harmless local commands
/// (never connecting to a real SSH host).
/// </summary>
public sealed class OpenSshSessionFactoryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "openssh-factory-" + Guid.NewGuid().ToString("N"));

    public OpenSshSessionFactoryTests()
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

    private SshEndpoint Endpoint(string? keyPath = null)
    {
        keyPath ??= Path.Combine(_root, "id_ed25519");
        if (!File.Exists(keyPath))
        {
            File.WriteAllText(keyPath, "dummy-key");
        }

        return new SshEndpoint
        {
            DisplayName = "pod-local-test",
            User = "root",
            Host = "203.0.113.55",
            SshPort = 17432,
            IdentityFile = keyPath
        };
    }

    [Fact]
    public async Task OpenAsync_MissingBinary_ThrowsWin32Exception_AndComputeSessionReturnsRedactedFail()
    {
        var missingExe = Path.Combine(_root, "nonexistent-ssh-binary-xyz");
        var factory = new OpenSshSessionFactory(() => missingExe);
        var endpoint = Endpoint();

        var act = async () => await factory.OpenAsync(endpoint, 18080, Path.Combine(_root, "cfg"), CancellationToken.None);
        await act.Should().ThrowAsync<Win32Exception>();

        // Verify full ComputeSession integration converts Win32Exception into a redacted ComputeConnectResult.Fail.
        await using var compute = new ComputeSession(
            "http://127.0.0.1:11434",
            factory,
            new StubTcpProbe(),
            Path.Combine(_root, "compute-cfg"),
            reservePort: () => 18080,
            connectTimeout: TimeSpan.FromMilliseconds(200),
            ready: new StubReadyProbe());

        var result = await compute.ConnectAsync(endpoint);
        result.Connected.Should().BeFalse();
        result.Message.Should().NotContain(endpoint.IdentityFile);
    }

    [Fact]
    public async Task OpenAsync_ShortLivedProcess_CapturesStderrRaisesExitedAndDisposesIdempotently()
    {
        var (shell, args) = OperatingSystem.IsWindows()
            ? ("cmd.exe", (IReadOnlyList<string>)["/c", "echo simulated-stderr-line 1>&2"])
            : ("/bin/sh", (IReadOnlyList<string>)["-c", "echo simulated-stderr-line >&2"]);

        var factory = new OpenSshSessionFactory(
            () => shell,
            _ => args,
            stderrDrainTimeout: TimeSpan.FromSeconds(2));

        var exitedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var configDir = Path.Combine(_root, "short-cfg");
        var session = await factory.OpenAsync(Endpoint(), 18080, configDir, CancellationToken.None);
        session.Exited += (_, _) => exitedTcs.TrySetResult();

        if (!session.HasExited)
        {
            await exitedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        // Wait briefly for stderr pump to drain via DisposeAsync.
        await session.DisposeAsync();
        await session.DisposeAsync();

        session.HasExited.Should().BeTrue();
        session.StandardError.Should().Contain("simulated-stderr-line");
        File.Exists(Path.Combine(configDir, "session.config")).Should().BeTrue();
    }

    [Fact]
    public async Task OpenAsync_RunningProcess_DisposeAsyncKillsProcessTreeWithinTimeout()
    {
        var (shell, args) = OperatingSystem.IsWindows()
            ? ("cmd.exe", (IReadOnlyList<string>)["/c", "ping -n 30 127.0.0.1 >nul"])
            : ("/bin/sh", (IReadOnlyList<string>)["-c", "sleep 30"]);

        var factory = new OpenSshSessionFactory(
            () => shell,
            _ => args,
            stderrDrainTimeout: TimeSpan.FromMilliseconds(500));

        var session = await factory.OpenAsync(Endpoint(), 18080, Path.Combine(_root, "long-cfg"), CancellationToken.None);
        session.HasExited.Should().BeFalse();

        await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        session.HasExited.Should().BeTrue();
    }

    [Fact]
    public void DefaultConstructorAndResolveSsh_ReturnNonEmptyBinaryName()
    {
        var factory = new OpenSshSessionFactory();
        factory.Should().NotBeNull();
        OpenSshSessionFactory.ResolveSsh().Should().NotBeNullOrWhiteSpace();
        OpenSshSessionFactory.ResolveSsh(string.Empty).Should().Be("ssh");
        OpenSshSessionFactory.ResolveSsh(Path.Combine(_root, "no-openssh-here")).Should().Be("ssh");

        var nullResolver = () => new OpenSshSessionFactory(null!);
        nullResolver.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public async Task OpenAsync_ZeroStderrDrainTimeout_HandlesPumpTimeoutAndProcessDisposeCleanly()
    {
        var (shell, args) = OperatingSystem.IsWindows()
            ? ("cmd.exe", (IReadOnlyList<string>)["/c", "ping -n 30 127.0.0.1 >nul"])
            : ("/bin/sh", (IReadOnlyList<string>)["-c", "sleep 30"]);

        var factory = new OpenSshSessionFactory(
            () => shell,
            _ => args,
            stderrDrainTimeout: TimeSpan.Zero);

        var session = await factory.OpenAsync(Endpoint(), 18080, Path.Combine(_root, "zero-drain-cfg"), CancellationToken.None);

        await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        session.HasExited.Should().BeTrue();
    }

    private sealed class StubTcpProbe : ITcpProbe
    {
        public Task<bool> CanConnectAsync(string host, int port, CancellationToken cancellationToken) =>
            Task.FromResult(false);
    }

    private sealed class StubReadyProbe : IOllamaReadyProbe
    {
        public Task<string?> VersionAsync(string baseUrl, CancellationToken cancellationToken) =>
            Task.FromResult<string?>("0.35.0");
    }
}
