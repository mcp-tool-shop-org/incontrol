using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using InControl.Core.Compute;

namespace InControl.Services.Compute;

/// <summary>
/// Starts OpenSSH with a config file and <c>-N</c>. The private key path is in the
/// config, not in the argument list. No remote command is sent.
/// </summary>
public sealed class OpenSshSessionFactory : ISshSessionFactory
{
    private static readonly TimeSpan DefaultStderrDrainTimeout = TimeSpan.FromSeconds(2);

    private readonly Func<string> _resolveSsh;
    private readonly Func<string, IReadOnlyList<string>> _buildArguments;
    private readonly TimeSpan _stderrDrainTimeout;

    public OpenSshSessionFactory()
        : this(ResolveSsh, SshLaunch.Arguments, DefaultStderrDrainTimeout)
    {
    }

    internal OpenSshSessionFactory(
        Func<string> resolveSsh,
        Func<string, IReadOnlyList<string>>? buildArguments = null,
        TimeSpan? stderrDrainTimeout = null)
    {
        _resolveSsh = resolveSsh ?? throw new ArgumentNullException(nameof(resolveSsh));
        _buildArguments = buildArguments ?? SshLaunch.Arguments;
        _stderrDrainTimeout = stderrDrainTimeout ?? DefaultStderrDrainTimeout;
    }

    public async Task<ISshSession> OpenAsync(
        SshEndpoint endpoint,
        int localPort,
        string configDirectory,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        Directory.CreateDirectory(configDirectory);
        var configPath = Path.Combine(configDirectory, "session.config");
        var knownHosts = Path.Combine(configDirectory, "known_hosts");
        var rendered = SshSessionConfig.Render(endpoint, localPort, knownHosts);
        await File.WriteAllTextAsync(configPath, rendered, cancellationToken).ConfigureAwait(false);

        // stdout stays inherited. ssh -N has nothing to read, and an unread redirected pipe can stall the process.
        var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = _resolveSsh(),
                UseShellExecute = false,
                RedirectStandardError = true,
                CreateNoWindow = true
            }
        };

        foreach (var argument in _buildArguments(configPath))
        {
            process.StartInfo.ArgumentList.Add(argument);
        }

        var started = false;
        try
        {
            started = process.Start();
            if (!started)
            {
                throw new InvalidOperationException("Could not start ssh.");
            }

            return new OpenSshSession(process, _stderrDrainTimeout);
        }
        catch
        {
            if (started)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
                {
                    // Process already exited during failed startup cleanup.
                }
            }

            process.Dispose();
            throw;
        }
    }

    internal static string ResolveSsh()
    {
        if (OperatingSystem.IsWindows())
        {
            var windows = Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh.exe");
            if (File.Exists(windows))
            {
                return windows;
            }
        }

        return "ssh";
    }

    private sealed class OpenSshSession : ISshSession
    {
        private readonly Process _process;
        private readonly TimeSpan _stderrDrainTimeout;
        private readonly StringBuilder _stderr = new();
        private readonly Task _pump;
        private int _disposed;

        public event EventHandler? Exited;

        public OpenSshSession(Process process, TimeSpan stderrDrainTimeout)
        {
            _process = process;
            _stderrDrainTimeout = stderrDrainTimeout;
            _process.EnableRaisingEvents = true;
            _process.Exited += (_, _) => Exited?.Invoke(this, EventArgs.Empty);
            _pump = Task.Run(PumpStderr);
        }

        public bool HasExited
        {
            get
            {
                try
                {
                    return _process.HasExited;
                }
                catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
                {
                    return true;
                }
            }
        }

        public string StandardError
        {
            get
            {
                lock (_stderr)
                {
                    return _stderr.ToString();
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try
            {
                if (!HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                // Already gone or access denied during process teardown.
            }

            try
            {
                await _pump.WaitAsync(_stderrDrainTimeout).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or ObjectDisposedException)
            {
                // The pipe closed with the process or a descendant held stderr open past the drain timeout.
            }

            _process.Dispose();
        }

        private async Task PumpStderr()
        {
            while (true)
            {
                string? line;
                try
                {
                    line = await _process.StandardError.ReadLineAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                {
                    break;
                }

                if (line is null)
                {
                    break;
                }

                lock (_stderr)
                {
                    if (_stderr.Length < 4000)
                    {
                        _stderr.AppendLine(line);
                    }
                }
            }
        }
    }
}
