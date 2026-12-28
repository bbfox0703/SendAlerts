using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using SendAlerts.Services;
using Serilog;

namespace SendAlerts.Watchdog;

sealed class Program
{
    private const string WatchdogMutexName = "Local\\SendAlerts-watchdog-instance";
    private static Mutex? _mutex;
    private static bool _mutexOwned;
    private static WatchdogPipeServer? _pipeServer;
    private static IProcessDetector _detector = new MutexProcessDetector();
    private static Timer? _checkTimer;
    private static TrayIcon? _trayIcon;
    private static readonly RestartBackoff _restartBackoff = new();
    private static readonly Stopwatch _uptime = Stopwatch.StartNew();

    [STAThread]
    public static void Main(string[] args)
    {
        InitializeLogging();

        try
        {
            Log.Information("=== SendAlerts Watchdog 啟動 ===");

            // Single instance check
            _mutex = new Mutex(true, WatchdogMutexName, out bool created);
            if (!created)
            {
                Log.Information("Watchdog 已在運行中，退出");
                return;
            }
            _mutexOwned = true;

            // Start pipe server for shutdown commands
            _pipeServer = new WatchdogPipeServer();
            _pipeServer.ShutdownRequested += OnShutdownRequested;
            _pipeServer.Start();

            // Start check timer (10 seconds)
            _checkTimer = new Timer(CheckDesktop, null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10));

            // Handle OS shutdown / session end: stop timer to avoid restarting Desktop during shutdown
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                Log.Information("[Watchdog] ProcessExit received, stopping timer");
                _checkTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            };

            if (OperatingSystem.IsWindows())
            {
                Microsoft.Win32.SystemEvents.SessionEnding += (_, args) =>
                {
                    Log.Information("[Watchdog] SessionEnding received (Reason: {Reason}), stopping timer", args.Reason);
                    _checkTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                    ShutdownApp();
                };
            }

            // Build Avalonia app with TrayIcon (no main window)
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, ShutdownMode.OnExplicitShutdown);
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Watchdog 發生致命錯誤");
        }
        finally
        {
            _checkTimer?.Dispose();
            _pipeServer?.Dispose();
            if (_trayIcon != null)
            {
                _trayIcon.IsVisible = false;
                _trayIcon.Dispose();
            }
            if (_mutexOwned)
            {
                try { _mutex?.ReleaseMutex(); }
                catch (ApplicationException) { /* not owned by this thread */ }
            }
            _mutex?.Dispose();
            Log.Information("=== SendAlerts Watchdog 結束 ===");
            Log.CloseAndFlush();
        }
    }

    /// <summary>
    /// Called after Avalonia app is initialized to set up TrayIcon.
    /// </summary>
    public static void InitializeTrayIcon()
    {
        _trayIcon = new TrayIcon
        {
            ToolTipText = "SendAlerts Watchdog",
            Menu = new NativeMenu()
        };

        // Load icon from embedded resource (PublishSingleFile safe)
        var stream = Assembly.GetExecutingAssembly()
            .GetManifestResourceStream("SendAlerts.Watchdog.ico");
        if (stream is not null)
        {
            _trayIcon.Icon = new WindowIcon(stream);
        }
        else
        {
            // Fallback: try file on disk
            var iconPath = Path.Combine(AppContext.BaseDirectory, "SendAlerts.Watchdog.ico");
            if (File.Exists(iconPath))
                _trayIcon.Icon = new WindowIcon(iconPath);
        }

        var exitItem = new NativeMenuItem("Exit Watchdog");
        exitItem.Click += (_, _) =>
        {
            Log.Information("[Watchdog] 使用者從 TrayIcon 退出");
            ShutdownApp();
        };
        _trayIcon.Menu.Items.Add(exitItem);
        _trayIcon.IsVisible = true;
    }

    private static void ShutdownApp()
    {
        if (Avalonia.Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime lifetime)
        {
            lifetime.Shutdown();
        }
    }

    private static void CheckDesktop(object? state)
    {
        try
        {
            if (_restartBackoff.ShouldLaunch(_detector.IsTargetRunning(), _uptime.Elapsed))
            {
                Log.Information("[Watchdog] Desktop not detected, restarting (consecutive launch {Count})",
                    _restartBackoff.ConsecutiveLaunches);
                _detector.LaunchTarget();
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[Watchdog] 偵測/啟動 Desktop 時發生錯誤");
        }
    }

    private static void OnShutdownRequested()
    {
        Log.Information("[Watchdog] 收到 Desktop 關閉通知，Watchdog 即將退出");
        // Must dispatch to UI thread
        Avalonia.Threading.Dispatcher.UIThread.Post(() => ShutdownApp());
    }

    private static void InitializeLogging()
    {
        var logDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "SendAlerts",
            "logs");

        Directory.CreateDirectory(logDirectory);

        var logFilePath = Path.Combine(logDirectory, "Watchdog-.log");

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .Enrich.WithProperty("Application", "SendAlerts.Watchdog")
            .WriteTo.Console(
                outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}")
            .WriteTo.File(
                path: logFilePath,
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 15,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}",
                shared: true)
            .CreateLogger();
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<WatchdogApp>()
            .UseWin32()
            .UseSkia()
            // Avalonia 12 no longer auto-registers a text shaper for manual backend
            // configuration; without this Setup() throws "No text shaping system configured".
            .UseHarfBuzz()
            .LogToTrace();
}
