using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Lumen.Models;
using Lumen.Services;

namespace Lumen;

public partial class App : Application
{
    private Mutex? _instanceMutex;
    private bool _ownsInstanceMutex;

    public static AppSettings Settings { get; private set; } = new();
    public static SessionStore Store { get; private set; } = new();

    /// <summary>
    /// Product version taken from the assembly (the csproj Version is the single
    /// source), so the window and settings labels cannot drift from the build.
    /// </summary>
    public static string VersionText { get; } = ResolveVersion();

    private static string ResolveVersion()
    {
        var assembly = typeof(App).Assembly;
        var informational = assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            int plus = informational.IndexOf('+');
            return plus > 0 ? informational[..plus] : informational;
        }

        var version = assembly.GetName().Version;
        return version is null ? "" : $"{version.Major}.{version.Minor}.{version.Build}";
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        try
        {
            _instanceMutex = new Mutex(true, @"Local\LumenTerminal.SingleInstance", out bool createdNew);
            _ownsInstanceMutex = createdNew;
            if (!createdNew)
            {
                if (!ActivateExistingWindow())
                {
                    MessageBox.Show(
                        "Lumen 已在运行，请在任务栏切换到已有窗口。",
                        "Lumen Terminal",
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                }
                Shutdown();
                return;
            }
        }
        catch
        {
            // If the mutex cannot be created, continue without the guard.
        }

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            WriteCrashLog(args.ExceptionObject as Exception);
        // Fire-and-forget tasks must report their failures here instead of being
        // collected silently.
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            WriteCrashLog(args.Exception);
            args.SetObserved();
        };

        Settings = SettingsService.Load();
        Store = new SessionStore();
        Store.Load();

        var window = new MainWindow(Settings, Store, e.Args);
        MainWindow = window;
        window.Show();

        ReportStartupWarnings();
    }

    /// <summary>
    /// Surfaces unreadable session/settings files: the damaged file was moved
    /// aside, so the user has to know their list was reset.
    /// </summary>
    private static void ReportStartupWarnings()
    {
        var warnings = new List<string>();
        if (SettingsService.LoadWarning is { } settingsWarning) warnings.Add(settingsWarning);
        if (Store.LoadWarning is { } storeWarning) warnings.Add(storeWarning);
        if (warnings.Count == 0) return;

        MessageBox.Show(
            string.Join(Environment.NewLine + Environment.NewLine, warnings),
            "Lumen Terminal",
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        LogService.WaitForPending(3000);
        try
        {
            if (_ownsInstanceMutex) _instanceMutex?.ReleaseMutex();
        }
        catch
        {
            // ignore
        }
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }

    private static bool ActivateExistingWindow()
    {
        try
        {
            using var current = Process.GetCurrentProcess();
            foreach (var process in Process.GetProcessesByName(current.ProcessName))
            {
                if (process.Id == current.Id) continue;
                IntPtr handle = process.MainWindowHandle;
                if (handle == IntPtr.Zero)
                {
                    process.Refresh();
                    handle = process.MainWindowHandle;
                }
                if (handle == IntPtr.Zero) continue;

                ShowWindow(handle, SwRestore);
                SetForegroundWindow(handle);
                return true;
            }
        }
        catch
        {
            // Fall through to the informational dialog.
        }
        return false;
    }

    public static void LogError(string context, Exception exception)
    {
        try
        {
            AppPaths.EnsureDataDirectory();
            File.AppendAllText(
                AppPaths.CrashLogFile,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{context}] {exception}{Environment.NewLine}{Environment.NewLine}");
        }
        catch
        {
            // best effort
        }
    }

    private const int SwRestore = 9;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    private DateTime _lastErrorDialogAt;
    private int _suppressedErrorDialogs;

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        WriteCrashLog(e.Exception);
        e.Handled = true;

        // A faulting render frame would otherwise open a modal dialog every frame.
        var now = DateTime.UtcNow;
        if ((now - _lastErrorDialogAt) < ErrorDialogInterval)
        {
            _suppressedErrorDialogs++;
            return;
        }

        _lastErrorDialogAt = now;
        string suppressed = _suppressedErrorDialogs > 0
            ? $"\n\n另外 {_suppressedErrorDialogs} 个同类错误已写入日志。"
            : "";
        _suppressedErrorDialogs = 0;

        MessageBox.Show(
            "Lumen 遇到未处理的错误：\n\n" + e.Exception.Message + suppressed + "\n\n详细信息已写入日志。",
            "Lumen Terminal",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
    }

    private static readonly TimeSpan ErrorDialogInterval = TimeSpan.FromSeconds(5);

    private static void WriteCrashLog(Exception? exception)
    {
        if (exception is null) return;
        LogError("unhandled", exception);
    }
}
