using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using G15Control.Core.Config;
using G15Control.Core.Ipc;
using Microsoft.Win32;

namespace G15Control.UI.Services;

public static class StartupRegistryHelper
{
    public const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string StartupApprovedRunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    public const string ValueName = "G15ControlUI";
    private static readonly byte[] StartupApprovedEnabledBytes = [0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00];

    public static string? GetRegisteredCommand()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(ValueName) as string;
        }
        catch
        {
            return null;
        }
    }

    public static string? ExtractExecutablePath(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        string trimmed = command.Trim();
        if (trimmed.StartsWith('"'))
        {
            int endQuote = trimmed.IndexOf('"', 1);
            return endQuote > 1 ? trimmed[1..endQuote] : null;
        }

        int space = trimmed.IndexOf(' ');
        return space > 0 ? trimmed[..space] : trimmed;
    }

    public static bool IsEnabled()
    {
        string? registeredExe = ExtractExecutablePath(GetRegisteredCommand());
        if (string.IsNullOrWhiteSpace(registeredExe) || !File.Exists(registeredExe))
            return false;

        string? currentExe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(currentExe))
            return true;

        return string.Equals(
            Path.GetFullPath(registeredExe),
            Path.GetFullPath(currentExe),
            StringComparison.OrdinalIgnoreCase);
    }

    public static bool SetEnabled(bool enable)
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key is null) return false;

            if (enable)
            {
                string? exe = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exe)) return false;
                key.SetValue(ValueName, $"\"{exe}\" --minimized");
                EnsureStartupApprovedEnabled();
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void EnsureStartupApprovedEnabled()
    {
        try
        {
            using RegistryKey? approvedKey = Registry.CurrentUser.OpenSubKey(StartupApprovedRunKeyPath, writable: true);
            if (approvedKey is null) return;

            if (approvedKey.GetValue(ValueName) is not null)
            {
                approvedKey.SetValue(ValueName, StartupApprovedEnabledBytes, RegistryValueKind.Binary);
            }
        }
        catch
        {
            // Non-fatal: StartupApproved key may not exist on fresh profiles
        }
    }
}

public static class UiPreferencesStore
{
    private static readonly string PrefsDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "G15Control");
    private static readonly string PrefsPath = Path.Combine(PrefsDir, "ui-prefs.json");

    public static UiUserPreferences Load()
    {
        try
        {
            if (File.Exists(PrefsPath))
            {
                string json = File.ReadAllText(PrefsPath);
                return JsonSerializer.Deserialize<UiUserPreferences>(json, IpcProtocol.JsonOptions) ?? new UiUserPreferences();
            }
        }
        catch { /* defaults */ }

        return new UiUserPreferences { StartWithWindows = StartupRegistryHelper.IsEnabled() };
    }

    public static void Save(UiUserPreferences prefs)
    {
        try
        {
            Directory.CreateDirectory(PrefsDir);
            string json = JsonSerializer.Serialize(prefs, IpcProtocol.JsonOptions);
            string tmpPath = PrefsPath + ".tmp";
            File.WriteAllText(tmpPath, json);
            File.Move(tmpPath, PrefsPath, overwrite: true);
        }
        catch { /* non-fatal */ }
    }
}

public static class AppIconLoader
{
    public static readonly Uri PackIconUri = new("pack://application:,,,/Assets/app.ico", UriKind.Absolute);

    public static ImageSource LoadAppIcon()
    {
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.UriSource = PackIconUri;
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }
}

public sealed record HotkeyRegistrationStatus(
    bool PhysicalGKeyRequested,
    bool PhysicalGKeyRegistered,
    int PhysicalGKeyErrorCode,
    bool CtrlAltGRequested,
    bool CtrlAltGRegistered,
    int CtrlAltGErrorCode)
{
    public string DescribePhysicalGKey()
    {
        if (!PhysicalGKeyRequested)
            return "Kapalı (Devre dışı)";
        if (PhysicalGKeyRegistered)
            return "Etkin • Fiziksel G Tuşu (VK_F17 / 0x80) kayıtlı (Fn+F9 korunur)";
        return PhysicalGKeyErrorCode == 1409
            ? "Kayıt Başarısız (Hata 1409: Başka uygulama / AWCC VK_F17'yi tutuyor)"
            : $"Kayıt Başarısız (Win32 Hata: {PhysicalGKeyErrorCode})";
    }

    public string DescribeCtrlAltG()
    {
        if (!CtrlAltGRequested)
            return "Kapalı";
        if (CtrlAltGRegistered)
            return "Etkin • Yedek kısayol (Ctrl + Alt + G) kayıtlı";
        return CtrlAltGErrorCode == 1409
            ? "Kayıt Başarısız (Hata 1409: Ctrl+Alt+G başka uygulama tarafından kullanılıyor)"
            : $"Kayıt Başarısız (Win32 Hata: {CtrlAltGErrorCode})";
    }
}

public sealed class GlobalHotkeyManager : IDisposable
{
    private const int WmHotkey = 0x0312;

    // Dell G15 5530 physical G-Key sends VK_F17 (0x80); Fn+F9 stays normal VK_F9 (never touched).
    public const int HotkeyIdPhysicalGKey = 0x4717;
    public const int HotkeyIdCtrlAltG = 0x4715;
    private const uint ModNone = 0x0000;
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint VkF17 = 0x80;
    private const uint VkG = 0x47;

    private HwndSource? _source;
    private IntPtr _hwnd;
    private bool _physicalGKeyRegistered;
    private bool _ctrlAltGRegistered;
    private Action? _onTriggered;

    public HotkeyRegistrationStatus ApplyRegistrations(
        Window window,
        bool enablePhysicalGKey,
        bool enableCtrlAltG,
        Action onTriggered)
    {
        UnregisterAll();
        _onTriggered = onTriggered;

        int gKeyErr = 0;
        int ctrlAltGErr = 0;

        if (!enablePhysicalGKey && !enableCtrlAltG)
        {
            return new HotkeyRegistrationStatus(false, false, 0, false, false, 0);
        }

        _hwnd = new WindowInteropHelper(window).EnsureHandle();
        _source = HwndSource.FromHwnd(_hwnd);
        _source?.AddHook(WndProc);

        if (enablePhysicalGKey)
        {
            _physicalGKeyRegistered = RegisterHotKey(_hwnd, HotkeyIdPhysicalGKey, ModNone, VkF17);
            if (!_physicalGKeyRegistered)
                gKeyErr = Marshal.GetLastWin32Error();
        }

        if (enableCtrlAltG)
        {
            _ctrlAltGRegistered = RegisterHotKey(_hwnd, HotkeyIdCtrlAltG, ModControl | ModAlt, VkG);
            if (!_ctrlAltGRegistered)
                ctrlAltGErr = Marshal.GetLastWin32Error();
        }

        return new HotkeyRegistrationStatus(
            PhysicalGKeyRequested: enablePhysicalGKey,
            PhysicalGKeyRegistered: _physicalGKeyRegistered,
            PhysicalGKeyErrorCode: gKeyErr,
            CtrlAltGRequested: enableCtrlAltG,
            CtrlAltGRegistered: _ctrlAltGRegistered,
            CtrlAltGErrorCode: ctrlAltGErr);
    }

    public void UnregisterAll()
    {
        if (_hwnd != IntPtr.Zero)
        {
            if (_physicalGKeyRegistered)
            {
                UnregisterHotKey(_hwnd, HotkeyIdPhysicalGKey);
                _physicalGKeyRegistered = false;
            }

            if (_ctrlAltGRegistered)
            {
                UnregisterHotKey(_hwnd, HotkeyIdCtrlAltG);
                _ctrlAltGRegistered = false;
            }
        }

        if (_source is not null)
        {
            _source.RemoveHook(WndProc);
            _source = null;
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey)
        {
            int id = wParam.ToInt32();
            if (id is HotkeyIdPhysicalGKey or HotkeyIdCtrlAltG)
            {
                _onTriggered?.Invoke();
                handled = true;
            }
        }

        return IntPtr.Zero;
    }

    public void Dispose() => UnregisterAll();

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
