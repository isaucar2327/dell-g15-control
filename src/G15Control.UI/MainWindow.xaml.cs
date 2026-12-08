using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using G15Control.Core.Models;
using G15Control.UI.Services;
using G15Control.UI.ViewModels;
using Wpf.Ui.Controls;

namespace G15Control.UI;

public partial class MainWindow : FluentWindow
{
    private static readonly TimeSpan[] TrayRetryDelays =
    [
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(3),
        TimeSpan.FromSeconds(6),
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(10)
    ];

    private readonly MainViewModel _vm;
    private readonly DispatcherTimer _pollTimer;
    private readonly GlobalHotkeyManager _hotkey = new();
    private readonly uint _taskbarCreatedMessage;

    private HwndSource? _hwndSource;
    private CancellationTokenSource? _trayRetryCts;
    private bool _explicitExit;
    private bool _pollingInFlight;
    private bool _serviceInitialized;
    private bool _serviceInitInFlight;
    private bool _suppressPollingDuringSilentBoot;

    public MainWindow(bool startMinimized = false)
    {
        InitializeComponent();

        _taskbarCreatedMessage = RegisterWindowMessageW("TaskbarCreated");

        // Clamp default window size to WorkArea so 1920x1080 @ 150% DPI (1280x688 DIPs) never clips
        var workArea = SystemParameters.WorkArea;
        Height = Math.Max(MinHeight, Math.Min(760, workArea.Height - 24));
        Width = Math.Max(MinWidth, Math.Min(1120, workArea.Width - 24));

        _vm = new MainViewModel();
        DataContext = _vm;

        var appIcon = AppIconLoader.LoadAppIcon();
        Icon = appIcon;
        AppTrayIcon.Icon = appIcon;

        _pollTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _pollTimer.Tick += PollTimer_Tick;

        _vm.HotkeyPreferencesChanged += ApplyHotkeys;

        Loaded += async (_, _) =>
        {
            EnsureTaskbarCreatedHook();
            EnsureTrayRegistered(forceReRegister: false);
            ApplyHotkeys();

            if (!_suppressPollingDuringSilentBoot && !startMinimized && IsVisible && WindowState != WindowState.Minimized)
            {
                _vm.SyncStartupRegistryState();
                await EnsureInitializedFromServiceOnceAsync();
                StartPolling();
            }
        };

        IsVisibleChanged += (_, _) => UpdatePollingState();
        StateChanged += (_, _) =>
        {
            if (_suppressPollingDuringSilentBoot)
                return;

            if (WindowState == WindowState.Minimized)
            {
                HideToTray();
            }
            else
            {
                UpdatePollingState();
            }
        };
    }

    /// <summary>
    /// Starts directly in the system tray when launched with --minimized without flashing on screen.
    /// Briefly initializes the WPF visual tree off-screen so WPF-UI.Tray NotifyIcon registers cleanly,
    /// then immediately hides the window and keeps polling stopped (0% CPU) until opened.
    /// </summary>
    public void InitializeSilentInTray()
    {
        _suppressPollingDuringSilentBoot = true;
        try
        {
            ShowInTaskbar = false;
            ShowActivated = false;
            Opacity = 0;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = -32000;
            Top = -32000;

            // Brief off-screen Show + UpdateLayout initializes WPF visual tree, HwndSource, and WPF-UI.Tray NotifyIcon
            Show();
            UpdateLayout();
            EnsureTaskbarCreatedHook();

            AppTrayIcon.Icon = AppIconLoader.LoadAppIcon();
            EnsureTrayRegistered(forceReRegister: false);
            ApplyHotkeys();

            Hide();
            RestoreNormalWindowPlacement();
        }
        catch (Exception ex)
        {
            App.LogCrash("InitializeSilentInTray", ex);
        }
        finally
        {
            _suppressPollingDuringSilentBoot = false;
            StopPolling();
        }
    }

    /// <summary>
    /// Called by single-instance wakeup signal when user clicks Desktop/Start shortcut again.
    /// </summary>
    public void BringToForeground()
    {
        ShowFromTray();
        bool prevTopmost = Topmost;
        Topmost = true;
        Topmost = prevTopmost;
        Focus();
    }

    /// <summary>
    /// Clean exit used by Tray Exit and App.OnSessionEnding (Windows shutdown/logoff).
    /// </summary>
    public void ForceExit()
    {
        if (_explicitExit) return;
        _explicitExit = true;
        CancelTrayRetries();
        StopPolling();
        RemoveTaskbarCreatedHook();
        _hotkey.Dispose();
        UnregisterTraySafe();
        Close();
    }

    private void RestoreNormalWindowPlacement()
    {
        var workArea = SystemParameters.WorkArea;
        Left = workArea.Left + Math.Max(0, (workArea.Width - Width) / 2.0);
        Top = workArea.Top + Math.Max(0, (workArea.Height - Height) / 2.0);
        ShowActivated = true;
        Opacity = 1;
    }

    private void EnsureTaskbarCreatedHook()
    {
        if (_hwndSource is not null)
            return;

        IntPtr hwnd = new WindowInteropHelper(this).EnsureHandle();
        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(WindowMessageHook);
    }

    private void RemoveTaskbarCreatedHook()
    {
        if (_hwndSource is not null)
        {
            _hwndSource.RemoveHook(WindowMessageHook);
            _hwndSource = null;
        }
    }

    private IntPtr WindowMessageHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_taskbarCreatedMessage != 0 && (uint)msg == _taskbarCreatedMessage && !_explicitExit)
        {
            // explorer.exe taskbar initialized late at Windows boot or restarted -> re-register tray icon
            Dispatcher.BeginInvoke(() => EnsureTrayRegistered(forceReRegister: true));
        }

        return IntPtr.Zero;
    }

    private void EnsureTrayRegistered(bool forceReRegister)
    {
        if (_explicitExit) return;

        try
        {
            if (forceReRegister && AppTrayIcon.IsRegistered)
            {
                try { AppTrayIcon.Unregister(); } catch { /* taskbar may have just restarted */ }
            }

            if (!AppTrayIcon.IsRegistered)
            {
                AppTrayIcon.Icon = AppIconLoader.LoadAppIcon();
                AppTrayIcon.Register();
            }
        }
        catch (Exception ex)
        {
            App.LogCrash("EnsureTrayRegistered", ex);
        }

        if (AppTrayIcon.IsRegistered)
        {
            CancelTrayRetries();
        }
        else
        {
            StartTrayRegistrationRetries();
        }
    }

    private void StartTrayRegistrationRetries()
    {
        if (_explicitExit) return;

        CancelTrayRetries();
        var cts = new CancellationTokenSource();
        _trayRetryCts = cts;
        CancellationToken ct = cts.Token;

        _ = Task.Run(async () =>
        {
            foreach (TimeSpan delay in TrayRetryDelays)
            {
                try
                {
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                if (ct.IsCancellationRequested || _explicitExit)
                    return;

                bool registered = false;
                try
                {
                    registered = await Dispatcher.InvokeAsync(() =>
                    {
                        if (_explicitExit) return true;
                        if (!AppTrayIcon.IsRegistered)
                        {
                            AppTrayIcon.Icon = AppIconLoader.LoadAppIcon();
                            AppTrayIcon.Register();
                        }
                        return AppTrayIcon.IsRegistered;
                    }, DispatcherPriority.Background, ct);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    App.LogCrash("TrayRetryLoop", ex);
                }

                if (registered)
                    return;
            }
        }, ct);
    }

    private void CancelTrayRetries()
    {
        try { _trayRetryCts?.Cancel(); } catch { }
        _trayRetryCts?.Dispose();
        _trayRetryCts = null;
    }

    private void UnregisterTraySafe()
    {
        try
        {
            if (AppTrayIcon.IsRegistered)
                AppTrayIcon.Unregister();
        }
        catch
        {
            // Non-fatal during exit
        }
    }

    private void ApplyHotkeys()
    {
        var status = _hotkey.ApplyRegistrations(
            this,
            _vm.EnablePhysicalGKey,
            _vm.EnableGModeHotkey,
            () => _ = _vm.ToggleGModeAsync());

        _vm.UpdateHotkeyRegistrationStatus(status);
    }

    private async Task EnsureInitializedFromServiceOnceAsync()
    {
        if (_serviceInitialized || _serviceInitInFlight)
            return;

        _serviceInitInFlight = true;
        try
        {
            await _vm.InitializeFromServiceAsync();
            _serviceInitialized = true;
        }
        catch (Exception ex)
        {
            App.LogCrash("InitializeFromServiceAsync", ex);
        }
        finally
        {
            _serviceInitInFlight = false;
        }
    }

    private void UpdatePollingState()
    {
        if (_suppressPollingDuringSilentBoot)
        {
            StopPolling();
            return;
        }

        // Strict zero-CPU rule: stop polling & UI drawing whenever hidden or minimized
        if (IsVisible && WindowState != WindowState.Minimized)
        {
            StartPolling();
        }
        else
        {
            StopPolling();
        }
    }

    private void StartPolling()
    {
        if (_suppressPollingDuringSilentBoot)
            return;

        if (!_pollTimer.IsEnabled)
        {
            _vm.SyncStartupRegistryState();
            if (!_serviceInitialized)
                _ = EnsureInitializedFromServiceOnceAsync();
            else
                _ = _vm.RefreshTelemetryAsync();

            _pollTimer.Start();
        }
    }

    private void StopPolling()
    {
        if (_pollTimer.IsEnabled)
            _pollTimer.Stop();
    }

    private async void PollTimer_Tick(object? sender, EventArgs e)
    {
        if (_pollingInFlight || _suppressPollingDuringSilentBoot || !IsVisible || WindowState == WindowState.Minimized)
            return;

        _pollingInFlight = true;
        try
        {
            await _vm.RefreshTelemetryAsync();
        }
        catch (Exception ex)
        {
            App.LogCrash("PollTimer_Tick", ex);
        }
        finally
        {
            _pollingInFlight = false;
        }
    }

    private void ShowFromTray()
    {
        if (Left < -10000 || Top < -10000 || Opacity < 1)
            RestoreNormalWindowPlacement();

        ShowInTaskbar = true;
        Visibility = Visibility.Visible;
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
        UpdatePollingState();
    }

    private void HideToTray()
    {
        StopPolling();
        ShowInTaskbar = false;
        Hide();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_explicitExit)
        {
            e.Cancel = true;
            HideToTray();
            return;
        }

        CancelTrayRetries();
        StopPolling();
        _pollTimer.Tick -= PollTimer_Tick;
        _vm.HotkeyPreferencesChanged -= ApplyHotkeys;
        RemoveTaskbarCreatedHook();
        _hotkey.Dispose();
        UnregisterTraySafe();
        base.OnClosing(e);
    }

    private void TrayIcon_LeftClick(Wpf.Ui.Tray.Controls.NotifyIcon sender, RoutedEventArgs e)
    {
        if (IsVisible && WindowState != WindowState.Minimized)
            HideToTray();
        else
            ShowFromTray();
    }

    private void TrayIcon_LeftDoubleClick(Wpf.Ui.Tray.Controls.NotifyIcon sender, RoutedEventArgs e)
    {
        ShowFromTray();
    }

    private void TrayShow_Click(object sender, RoutedEventArgs e) => ShowFromTray();

    private async void TrayProfile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.MenuItem { Tag: ProfileId pid })
        {
            await _vm.ApplyProfileAsync(pid);
        }
    }

    private async void TrayFailSafe_Click(object sender, RoutedEventArgs e)
        => await _vm.TriggerFailSafeAsync();

    private void TrayExit_Click(object sender, RoutedEventArgs e)
    {
        ForceExit();
        Application.Current.Shutdown();
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterWindowMessageW(string lpString);
}
