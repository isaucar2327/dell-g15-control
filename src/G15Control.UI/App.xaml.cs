using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace G15Control.UI;

public partial class App : Application
{
    private const string MutexName = "Local\\G15Control.UI.SingleInstance";
    private const string ShowEventName = "Local\\G15Control.UI.ShowWindowEvent";

    private static readonly string CrashLogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "G15Control",
        "ui-crash.log");

    private Mutex? _singleInstanceMutex;
    private bool _ownsMutex;
    private EventWaitHandle? _showWindowEvent;
    private RegisteredWaitHandle? _registeredWait;
    private MainWindow? _mainWindow;

    public static void LogCrash(string source, Exception? ex)
    {
        try
        {
            string? dir = Path.GetDirectoryName(CrashLogPath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            string entry = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}] [{source}] {ex}{Environment.NewLine}{new string('-', 60)}{Environment.NewLine}";
            File.AppendAllText(CrashLogPath, entry);
        }
        catch
        {
            // Never throw from crash logger
        }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        RegisterGlobalExceptionHandlers();

        _singleInstanceMutex = new Mutex(true, MutexName, out bool createdNew);
        _ownsMutex = createdNew;
        if (!createdNew)
        {
            // Bring existing tray/hidden instance to foreground instead of opening duplicate
            try
            {
                using var existingEvent = EventWaitHandle.OpenExisting(ShowEventName);
                existingEvent.Set();
            }
            catch
            {
                // Existing instance may still be initializing
            }

            Shutdown();
            return;
        }

        base.OnStartup(e);

        try
        {
            _showWindowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);

            bool startMinimized = e.Args.Any(a =>
                a.Equals("--minimized", StringComparison.OrdinalIgnoreCase) ||
                a.Equals("-m", StringComparison.OrdinalIgnoreCase));

            _mainWindow = new MainWindow(startMinimized);
            MainWindow = _mainWindow;

            StartSingleInstanceSignalListener();

            if (startMinimized)
            {
                // Strictly silent launch directly in tray: off-screen Show/Register/Hide so WPF-UI NotifyIcon registers cleanly (0% CPU)
                _mainWindow.InitializeSilentInTray();
            }
            else
            {
                _mainWindow.Show();
            }
        }
        catch (Exception ex)
        {
            LogCrash("OnStartup", ex);
            throw;
        }
    }

    private void RegisterGlobalExceptionHandlers()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogCrash("DispatcherUnhandledException", e.Exception);
        // Keep tray app alive on transient startup/service-unavailable UI exceptions
        e.Handled = true;
    }

    private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        LogCrash("AppDomain.UnhandledException", e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString()));
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        LogCrash("TaskScheduler.UnobservedTaskException", e.Exception);
        e.SetObserved();
    }

    private void StartSingleInstanceSignalListener()
    {
        if (_showWindowEvent is null) return;

        // Non-blocking OS threadpool wait (does not park a managed thread or race with Dispose on exit)
        _registeredWait = ThreadPool.RegisterWaitForSingleObject(
            _showWindowEvent,
            (_, timedOut) =>
            {
                if (!timedOut)
                {
                    Dispatcher.BeginInvoke(() => _mainWindow?.BringToForeground());
                }
            },
            state: null,
            millisecondsTimeOutInterval: Timeout.Infinite,
            executeOnlyOnce: false);
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        // Never block Windows shutdown / logoff / restart
        _mainWindow?.ForceExit();
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        DispatcherUnhandledException -= OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException -= OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;

        if (_registeredWait is not null)
        {
            using var unregistered = new ManualResetEvent(false);
            if (_registeredWait.Unregister(unregistered))
                unregistered.WaitOne(TimeSpan.FromSeconds(1));
            _registeredWait = null;
        }

        _showWindowEvent?.Dispose();
        _showWindowEvent = null;

        if (_ownsMutex)
        {
            try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
            _ownsMutex = false;
        }
        _singleInstanceMutex?.Dispose();
        _singleInstanceMutex = null;

        base.OnExit(e);
    }
}
