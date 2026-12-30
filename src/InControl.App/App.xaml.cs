using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.UI.Xaml;
using InControl.App.Services;

namespace InControl.App;

/// <summary>
/// Application entry point and DI container host.
/// </summary>
public partial class App : Application
{
    private IHost? _host;
    private int _shutdownStarted;

    public App()
    {
        // An MSIX launch starts in System32. appsettings.json and the voice data are beside the exe.
        Directory.SetCurrentDirectory(AppContext.BaseDirectory);

        InitializeComponent();

        // Set up global exception handling
        UnhandledException += OnUnhandledException;
        System.AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    /// <summary>
    /// Gets the application's service provider.
    /// </summary>
    public static IServiceProvider Services
    {
        get
        {
            var host = ((App)Current)._host
                ?? throw new InvalidOperationException("Application host has not been initialized.");
            return host.Services;
        }
    }

    /// <summary>
    /// Gets a service from the DI container.
    /// </summary>
    public static T GetService<T>() where T : class => Services.GetRequiredService<T>();

    /// <summary>
    /// The main window.
    /// </summary>
    public static MainWindow? MainWindow { get; private set; }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            // Check for crash recovery BEFORE initializing
            CrashRecoveryService.Instance.CheckForCrashRecovery();

            // Set crash marker (cleared on clean exit)
            CrashRecoveryService.Instance.SetCrashMarker();

            // Initialize DI container after XAML framework is fully initialized
            _host = CreateHostBuilder().Build();
            await _host.StartAsync();

            // Lay saved settings over the defaults before any page reads them.
            _ = _host.Services.GetService<InControl.Services.Interfaces.ISettingsService>();

            MainWindow = new MainWindow();
            MainWindow.Closed += OnMainWindowClosed;
            MainWindow.Activate();
        }
        catch (Exception ex)
        {
            // Log fatal error
            LogFatalError(ex);
            throw;
        }
    }

    private void OnMainWindowClosed(object sender, WindowEventArgs args)
    {
        ShutdownHost();
    }

    private void ShutdownHost()
    {
        if (Interlocked.Exchange(ref _shutdownStarted, 1) != 0)
        {
            return;
        }

        var host = Interlocked.Exchange(ref _host, null);
        if (host is not null)
        {
            try
            {
                // Execute stop + async disposal on the thread pool so WinUI DispatcherQueue continuations cannot deadlock.
                var shutdownTask = Task.Run(async () =>
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    try
                    {
                        await host.StopAsync(cts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        // Shutdown timeout reached; proceed with resource disposal.
                    }
                    finally
                    {
                        if (host is IAsyncDisposable asyncDisposable)
                        {
                            await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                        }
                        else
                        {
                            host.Dispose();
                        }
                    }
                });

                shutdownTask.Wait(TimeSpan.FromSeconds(6));
            }
            catch (Exception ex)
            {
                LogFatalError(ex);
            }
        }

        try
        {
            Serilog.Log.CloseAndFlush();
        }
        catch
        {
            // Best-effort log flush during exit.
        }

        // Clean shutdown - clear crash marker after singletons and logs have finished flushing.
        CrashRecoveryService.Instance.ClearCrashMarker();
    }

    private void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        LogFatalError(e.Exception);

        // Keep the window open. A bug in one handler should not end the session.
        e.Handled = true;
        try
        {
            MainWindow?.ShowNotice("Something went wrong, but InControl kept running. Details are in the crash log.");
        }
        catch
        {
            // The window may be closing. The log has the details.
        }
    }

    private void OnDomainUnhandledException(object sender, System.UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            LogFatalError(ex);
        }
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        LogFatalError(e.Exception);
        e.SetObserved(); // Prevent app crash from unobserved task exceptions
    }

    private static void LogFatalError(Exception ex)
    {
        try
        {
            System.Diagnostics.Debug.WriteLine($"FATAL: {ex}");
            var logPath = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "InControl", "Logs", "crash.log");
            var logDirectory = System.IO.Path.GetDirectoryName(logPath);
            if (!string.IsNullOrEmpty(logDirectory))
            {
                System.IO.Directory.CreateDirectory(logDirectory);
            }

            var crashInfo = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] FATAL CRASH\n" +
                           $"Version: {System.Reflection.Assembly.GetExecutingAssembly().GetName().Version}\n" +
                           $"Exception: {ex.GetType().FullName}\n" +
                           $"Message: {ex.Message}\n" +
                           $"StackTrace:\n{ex.StackTrace}\n";

            if (ex.InnerException != null)
            {
                crashInfo += $"\nInner Exception: {ex.InnerException.GetType().FullName}\n" +
                            $"Inner Message: {ex.InnerException.Message}\n" +
                            $"Inner StackTrace:\n{ex.InnerException.StackTrace}\n";
            }

            System.IO.File.WriteAllText(logPath, crashInfo);
        }
        catch
        {
            // Can't do much if logging fails
        }
    }

    private static IHostBuilder CreateHostBuilder()
    {
        return Host.CreateDefaultBuilder()
            .ConfigureServices((context, services) =>
            {
                // Configuration is set up in Startup
                Startup.ConfigureServices(services, context.Configuration);
            });
    }
}
