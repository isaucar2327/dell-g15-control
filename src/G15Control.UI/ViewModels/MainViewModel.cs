using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using G15Control.Core.Config;
using G15Control.Core.Constants;
using G15Control.Core.Models;
using G15Control.Core.Safety;
using G15Control.UI.Services;

namespace G15Control.UI.ViewModels;

public sealed record BiosModeOption(byte ModeId, string Label);
public sealed record BoostModeOption(int Index, string Label);

public sealed record ProfileComparisonRow(
    ProfileId Id,
    string Name,
    string BiosMode,
    string FanBehavior,
    string CpuBoost,
    string EppPair,
    string TccCeiling,
    string GpuLimit,
    bool IsActive);

public sealed record DellServiceDisplayItem(
    string ServiceName,
    string DisplayName,
    string StateText,
    string StartType,
    Brush BadgeBrush,
    bool IsPrimaryConflict);

public sealed partial class MainViewModel : ObservableObject
{
    private static readonly SolidColorBrush BrushSafetyOk = FreezeBrush(0x14, 0x53, 0x2D);
    private static readonly SolidColorBrush BrushSafetyFloor = FreezeBrush(0x9A, 0x34, 0x12);
    private static readonly SolidColorBrush BrushSafetyDanger = FreezeBrush(0x99, 0x1B, 0x1B);
    private static readonly SolidColorBrush BrushSafetyDisconnected = FreezeBrush(0x92, 0x40, 0x0E);

    private static readonly SolidColorBrush BrushSvcRunning = FreezeBrush(0xB9, 0x1C, 0x1C);
    private static readonly SolidColorBrush BrushSvcDisabled = FreezeBrush(0x15, 0x80, 0x3D);
    private static readonly SolidColorBrush BrushSvcStopped = FreezeBrush(0xB4, 0x53, 0x09);
    private static readonly SolidColorBrush BrushSvcUnknown = FreezeBrush(0x47, 0x55, 0x69);

    private static readonly TimeSpan HotkeyDebounceInterval = TimeSpan.FromMilliseconds(400);

    private readonly IpcClient _ipc = new();
    private bool _suppressCurveRebuild;
    private bool _syncingStartupRegistry;
    private long _lastGModeToggleTimestamp;

    public IReadOnlyList<BiosModeOption> BiosModeOptions { get; } =
    [
        new(AwccOpcodes.ModeManual, "Manuel Fan / Eğri + Taban Kilidi (0x00)"),
        new(AwccOpcodes.ModeBatterySaver, "Pil Tasarrufu (0xA5)"),
        new(AwccOpcodes.ModeQuiet, "Sessiz (0xA3)"),
        new(AwccOpcodes.ModeBalanced, "Dengeli (0xA0)"),
        new(AwccOpcodes.ModePerformance, "Performans (0xA1)")
    ];

    public IReadOnlyList<BoostModeOption> BoostModeOptions { get; } =
    [
        new(0, "0 — Kapalı (Disabled)"),
        new(1, "1 — Etkin (Enabled)"),
        new(2, "2 — Agresif (Aggressive)"),
        new(3, "3 — Verimli Etkin (Efficient Enabled)"),
        new(4, "4 — Verimli Agresif (Efficient Aggressive)"),
        new(5, "5 — Garantili Agresif"),
        new(6, "6 — Verimli Garantili Agresif")
    ];

    public ObservableCollection<ProfileComparisonRow> ProfileComparisonRows { get; } = [];
    public ObservableCollection<DellServiceDisplayItem> DellServicesList { get; } = [];

    // Connection & global state
    [ObservableProperty] private bool _serviceConnected;
    [ObservableProperty] private string _serviceStatusText = "Servis bağlantısı bekleniyor...";
    [ObservableProperty] private string _activeBiosModeText = "BIOS: --";
    [ObservableProperty] private string _gameShiftText = "G-Mode: Kapalı";
    [ObservableProperty] private string _trayTooltip = "Dell G15 Kontrol Merkezi";
    [ObservableProperty] private string _statusFeedback = "Hazır";
    [ObservableProperty] private string _discoverySummary = "Keşif verisi bekleniyor (G15ControlService)...";

    // AWCC conflict state
    [ObservableProperty] private bool _dellConflictDetected;
    [ObservableProperty] private string _dellConflictBannerText = string.Empty;
    [ObservableProperty] private string _dellServicesSummary = "Servis durumu bekleniyor...";
    [ObservableProperty] private bool _dellServiceActionBusy;
    public bool IsDellServiceActionIdle => !DellServiceActionBusy;

    // Active profile state + dynamic button texts
    [ObservableProperty] private ProfileId _activeProfile = ProfileId.Balanced;
    public bool IsPowerSaver => ActiveProfile == ProfileId.PowerSaver;
    public bool IsBalanced => ActiveProfile == ProfileId.Balanced;
    public bool IsPerformance => ActiveProfile == ProfileId.Performance;
    public bool IsUltraGMode => ActiveProfile == ProfileId.UltraGMode;
    public bool IsCustom => ActiveProfile == ProfileId.Custom;

    public string PowerSaverButtonText => IsPowerSaver ? "Aktif" : "Etkinleştir";
    public string BalancedButtonText => IsBalanced ? "Aktif" : "Etkinleştir";
    public string PerformanceButtonText => IsPerformance ? "Aktif" : "Etkinleştir";
    public string UltraGModeButtonText => IsUltraGMode ? "G-Mode Aktif" : "G-Mode Aç";
    public string CustomButtonText => IsCustom ? "Aktif" : "Özel'i Uygula";

    // Top telemetry cards
    [ObservableProperty] private string _cpuTempText = "-- °C";
    [ObservableProperty] private string _cpuSubText = "Etkin: -- GHz | Yük: --%";
    [ObservableProperty] private string _cpuTccText = "TCC: --";

    [ObservableProperty] private string _gpuNameText = "RTX 4050 Laptop";
    [ObservableProperty] private string _gpuTempText = "-- °C";
    [ObservableProperty] private string _gpuPowerText = "-- W";
    [ObservableProperty] private string _gpuSubText = "Saat: -- MHz | Yük: --%";

    [ObservableProperty] private string _fan1NameText = "CPU Fanı (0x32)";
    [ObservableProperty] private string _fan1RpmText = "-- RPM";
    [ObservableProperty] private int _fan1Percent;
    [ObservableProperty] private string _fan1SubText = "Tahmini: --% | Boost: --";

    [ObservableProperty] private string _fan2NameText = "GPU Fanı (0x33)";
    [ObservableProperty] private string _fan2RpmText = "-- RPM";
    [ObservableProperty] private int _fan2Percent;
    [ObservableProperty] private string _fan2SubText = "Tahmini: --% | Boost: --";

    [ObservableProperty] private string _batteryPercentText = "--%";
    [ObservableProperty] private string _batterySubText = "Adaptör: --";

    // Live hardware values for "Profil Detayları & Canlı Ayarlar" tab
    [ObservableProperty] private string _liveBiosModeValue = "--";
    [ObservableProperty] private string _liveGameShiftValue = "Kapalı";
    [ObservableProperty] private string _liveCpuBoostValue = "--";
    [ObservableProperty] private string _liveEppValue = "P: --% | E: --%";
    [ObservableProperty] private string _liveTccValue = "--";
    [ObservableProperty] private string _liveGpuLockValue = "Serbest";
    [ObservableProperty] private string _liveGpuPowerLimitValue = "-- W";
    [ObservableProperty] private string _liveSafetyValue = "Normal";

    // Safety status banner
    [ObservableProperty] private string _safetyBannerText = "Güvenlik Motoru Hazır (75°C→%60, 85°C→%85, 93/84°C 3sn→%100)";
    [ObservableProperty] private Brush _safetyBannerBrush = BrushSafetyOk;

    // Custom profile editor properties
    [ObservableProperty] private byte _customBiosMode = AwccOpcodes.ModeManual;
    [ObservableProperty] private int _customBoostMode = 4;
    [ObservableProperty] private int _customEppP = 35;
    [ObservableProperty] private int _customEppE = 45;
    [ObservableProperty] private int _customCpuMaxFreq;
    [ObservableProperty] private bool _customGpuClockLockEnabled;
    [ObservableProperty] private int _customGpuMaxClock = 2100;
    [ObservableProperty] private int _customTccOffset = 10;

    // Custom fan mode: Curve (5 points) vs FixedPercent (direct CPU/GPU %)
    [ObservableProperty] private CustomFanMode _customFanMode = CustomFanMode.Curve;
    [ObservableProperty] private int _fixedCpuFanPercent = 60;
    [ObservableProperty] private int _fixedGpuFanPercent = 60;
    [ObservableProperty] private bool _syncFixedFans = true;

    public bool IsCustomFanCurveMode
    {
        get => CustomFanMode == CustomFanMode.Curve;
        set
        {
            if (value) CustomFanMode = CustomFanMode.Curve;
        }
    }

    public bool IsCustomFanFixedMode
    {
        get => CustomFanMode == CustomFanMode.FixedPercent;
        set
        {
            if (value) CustomFanMode = CustomFanMode.FixedPercent;
        }
    }

    public bool CanEditGpuFixedFan => !SyncFixedFans;
    public string CustomTccLabel => $"{AwccOpcodes.ComputeTccCeilingC(CustomTccOffset)}°C (-{CustomTccOffset}°C)";

    [ObservableProperty] private int _curve40 = 20;
    [ObservableProperty] private int _curve55 = 35;
    [ObservableProperty] private int _curve70 = 55;
    [ObservableProperty] private int _curve80 = 75;
    [ObservableProperty] private int _curve90 = 95;

    [ObservableProperty] private PointCollection _userCurvePoints = new();
    [ObservableProperty] private PointCollection _effectiveCurvePoints = new();
    [ObservableProperty] private PointCollection _safetyFloorPoints = new();

    // UI preferences & live hotkey status
    [ObservableProperty] private bool _startWithWindows;
    [ObservableProperty] private string _startWithWindowsStatusText = "Kapalı • Windows açılışında otomatik başlamaz";
    [ObservableProperty] private bool _enablePhysicalGKey = true;
    [ObservableProperty] private string _physicalGKeyStatusText = "Hazırlanıyor (VK_F17 / 0x80)...";
    [ObservableProperty] private bool _enableGModeHotkey;
    [ObservableProperty] private string _ctrlAltGStatusText = "Kapalı";

    public event Action? HotkeyPreferencesChanged;

    public MainViewModel()
    {
        var prefs = UiPreferencesStore.Load();
        _startWithWindows = StartupRegistryHelper.IsEnabled();
        _enablePhysicalGKey = prefs.EnablePhysicalGKey;
        _enableGModeHotkey = prefs.EnableGModeHotkey;
        UpdateStartupStatusText();

        RebuildCurvePreview();
        RebuildProfileComparisonTable();
    }

    private static SolidColorBrush FreezeBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    partial void OnDellServiceActionBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(IsDellServiceActionIdle));
    }

    partial void OnActiveProfileChanged(ProfileId value)
    {
        OnPropertyChanged(nameof(IsPowerSaver));
        OnPropertyChanged(nameof(IsBalanced));
        OnPropertyChanged(nameof(IsPerformance));
        OnPropertyChanged(nameof(IsUltraGMode));
        OnPropertyChanged(nameof(IsCustom));

        OnPropertyChanged(nameof(PowerSaverButtonText));
        OnPropertyChanged(nameof(BalancedButtonText));
        OnPropertyChanged(nameof(PerformanceButtonText));
        OnPropertyChanged(nameof(UltraGModeButtonText));
        OnPropertyChanged(nameof(CustomButtonText));

        RebuildProfileComparisonTable();
    }

    partial void OnCustomBiosModeChanged(byte value) => RebuildProfileComparisonTable();
    partial void OnCustomBoostModeChanged(int value) => RebuildProfileComparisonTable();
    partial void OnCustomEppPChanged(int value) => RebuildProfileComparisonTable();
    partial void OnCustomEppEChanged(int value) => RebuildProfileComparisonTable();
    partial void OnCustomGpuClockLockEnabledChanged(bool value) => RebuildProfileComparisonTable();
    partial void OnCustomGpuMaxClockChanged(int value) => RebuildProfileComparisonTable();

    partial void OnCustomFanModeChanged(CustomFanMode value)
    {
        OnPropertyChanged(nameof(IsCustomFanCurveMode));
        OnPropertyChanged(nameof(IsCustomFanFixedMode));
        RebuildProfileComparisonTable();
    }

    partial void OnFixedCpuFanPercentChanged(int value)
    {
        if (SyncFixedFans && FixedGpuFanPercent != value)
            FixedGpuFanPercent = value;
        RebuildProfileComparisonTable();
    }

    partial void OnFixedGpuFanPercentChanged(int value)
    {
        RebuildProfileComparisonTable();
    }

    partial void OnSyncFixedFansChanged(bool value)
    {
        if (value && FixedGpuFanPercent != FixedCpuFanPercent)
            FixedGpuFanPercent = FixedCpuFanPercent;
        OnPropertyChanged(nameof(CanEditGpuFixedFan));
        RebuildProfileComparisonTable();
    }

    partial void OnCustomTccOffsetChanged(int value)
    {
        OnPropertyChanged(nameof(CustomTccLabel));
        RebuildProfileComparisonTable();
    }

    partial void OnCurve40Changed(int value) => RebuildCurvePreview();
    partial void OnCurve55Changed(int value) => RebuildCurvePreview();
    partial void OnCurve70Changed(int value) => RebuildCurvePreview();
    partial void OnCurve80Changed(int value) => RebuildCurvePreview();
    partial void OnCurve90Changed(int value) => RebuildCurvePreview();

    partial void OnStartWithWindowsChanged(bool value)
    {
        if (_syncingStartupRegistry)
        {
            UpdateStartupStatusText();
            return;
        }

        bool ok = StartupRegistryHelper.SetEnabled(value);
        bool actual = StartupRegistryHelper.IsEnabled();
        if (actual != value)
        {
            _syncingStartupRegistry = true;
            try { StartWithWindows = actual; }
            finally { _syncingStartupRegistry = false; }
        }

        UpdateStartupStatusText();
        SaveUiPrefs();
        StatusFeedback = ok
            ? (actual ? "Windows açılışında sistem tepsisinde otomatik başlatma etkinleştirildi." : "Windows açılışında otomatik başlatma kapatıldı.")
            : "Kayıt defteri başlangıç ayarı güncellenemedi.";
    }

    public void SyncStartupRegistryState()
    {
        bool actual = StartupRegistryHelper.IsEnabled();
        if (StartWithWindows != actual)
        {
            _syncingStartupRegistry = true;
            try { StartWithWindows = actual; }
            finally { _syncingStartupRegistry = false; }
        }
        UpdateStartupStatusText();
    }

    private void UpdateStartupStatusText()
    {
        string? cmd = StartupRegistryHelper.GetRegisteredCommand();
        bool valid = StartupRegistryHelper.IsEnabled();
        if (valid && !string.IsNullOrWhiteSpace(cmd))
            StartWithWindowsStatusText = $"Etkin • HKCU\\...\\Run\\G15ControlUI = {cmd}";
        else if (!string.IsNullOrWhiteSpace(cmd))
            StartWithWindowsStatusText = $"Eski/geçersiz yol tespit edildi ({cmd}) — yeniden etkinleştirin";
        else
            StartWithWindowsStatusText = "Kapalı • Windows açılışında otomatik başlamaz";
    }

    partial void OnEnablePhysicalGKeyChanged(bool value)
    {
        SaveUiPrefs();
        HotkeyPreferencesChanged?.Invoke();
    }

    partial void OnEnableGModeHotkeyChanged(bool value)
    {
        SaveUiPrefs();
        HotkeyPreferencesChanged?.Invoke();
    }

    public void UpdateHotkeyRegistrationStatus(HotkeyRegistrationStatus status)
    {
        PhysicalGKeyStatusText = status.DescribePhysicalGKey();
        CtrlAltGStatusText = status.DescribeCtrlAltG();

        if ((status.PhysicalGKeyRequested && !status.PhysicalGKeyRegistered)
            || (status.CtrlAltGRequested && !status.CtrlAltGRegistered))
        {
            StatusFeedback = status.PhysicalGKeyRequested && !status.PhysicalGKeyRegistered
                ? $"G Tuşu uyarısı: {PhysicalGKeyStatusText}"
                : $"Kısayol uyarısı: {CtrlAltGStatusText}";
        }
    }

    private void SaveUiPrefs()
    {
        UiPreferencesStore.Save(new UiUserPreferences
        {
            StartWithWindows = StartWithWindows,
            StartMinimized = true,
            EnablePhysicalGKey = EnablePhysicalGKey,
            EnableGModeHotkey = EnableGModeHotkey
        });
    }

    public async Task InitializeFromServiceAsync()
    {
        var settingsResp = await _ipc.GetSettingsAsync();
        if (settingsResp.Success && settingsResp.CustomSettings is not null)
        {
            LoadCustomSettingsIntoEditor(settingsResp.CustomSettings);
            if (settingsResp.ActiveProfile.HasValue)
                ActiveProfile = settingsResp.ActiveProfile.Value;
        }

        var discResp = await _ipc.GetDiscoveryAsync();
        if (discResp.Success && discResp.Discovery is not null)
        {
            var d = discResp.Discovery;
            DiscoverySummary =
                $"WMI: {(d.WmiAvailable ? "OK" : "KAPALI")} (0x{d.RawCounts:X8}) | " +
                $"Fanlar: [{string.Join(", ", d.FanIds.Select(f => $"0x{f:X2}"))}] | " +
                $"Sensörler: [{string.Join(", ", d.SensorIds.Select(s => $"0x{s:X}"))}] | " +
                $"USTT Modlar: [{string.Join(", ", d.SupportedModes.Select(m => $"0x{m:X2}"))}] | " +
                $"NVML: {(d.NvmlAvailable ? d.GpuName : "Yok")} | TCC: {(d.TccSupported ? "Destekli" : "Desteksiz / BIOS Vars.")}";
        }

        await RefreshDellServicesAsync();
        await RefreshTelemetryAsync();
    }

    public async Task RefreshTelemetryAsync()
    {
        var resp = await _ipc.GetTelemetryAsync();
        if (!resp.Success || resp.Telemetry is null)
        {
            ServiceConnected = false;
            ServiceStatusText = resp.Error ?? "Servis bağlantısı yok";
            SafetyBannerText = "G15ControlService bağlantısı kurulamadı. scripts\\install-service.ps1 ile servisin kurulu olduğundan emin olun.";
            SafetyBannerBrush = BrushSafetyDisconnected;
            TrayTooltip = "Dell G15 Kontrol — Servis Bağlı Değil";
            return;
        }

        ApplyTelemetry(resp.Telemetry);
    }

    private void ApplyTelemetry(TelemetrySnapshot t)
    {
        ServiceConnected = true;
        ServiceStatusText = t.ServiceHealthy ? "Servis Aktif • WinRing0 Yok • Vanguard Uyumlu" : "Servis Kısmi Modda";
        ActiveProfile = t.ActiveProfile;

        string biosLabel = t.ActiveBiosMode.HasValue
            ? AwccOpcodes.GetModeName(t.ActiveBiosMode.Value)
            : "--";

        ActiveBiosModeText = $"BIOS: {biosLabel}";
        GameShiftText = t.GameShiftActive ? "G-Mode: AKTİF" : "G-Mode: Kapalı";

        CpuTempText = t.Cpu.TemperatureC.HasValue ? $"{t.Cpu.TemperatureC.Value} °C" : "-- °C";
        CpuSubText = $"Etkin: {t.Cpu.EffectiveClockGHz:0.00} GHz | Yük: {t.Cpu.UtilizationPercent:0}%";

        string tccDisplay;
        if (t.Cpu.TccOffsetC.HasValue)
        {
            int ceil = AwccOpcodes.ComputeTccCeilingC(t.Cpu.TccOffsetC.Value);
            tccDisplay = t.Cpu.TccOffsetC.Value == 0
                ? $"{ceil}°C (Ofset 0)"
                : $"{ceil}°C (-{t.Cpu.TccOffsetC.Value})";
        }
        else
        {
            tccDisplay = t.Cpu.TccSupported ? "100°C (Vars.)" : "BIOS Vars. (Desteksiz)";
        }
        CpuTccText = $"TCC: {tccDisplay}";

        GpuNameText = string.IsNullOrWhiteSpace(t.Gpu.Name) ? "RTX 4050 Laptop" : t.Gpu.Name.Replace("NVIDIA GeForce ", "");
        GpuTempText = t.Gpu.TemperatureC.HasValue ? $"{t.Gpu.TemperatureC.Value} °C" : "-- °C";
        GpuPowerText = t.Gpu.PowerWatts.HasValue
            ? $"{t.Gpu.PowerWatts.Value:0.0} W" + (t.Gpu.EnforcedPowerLimitWatts.HasValue ? $" / {t.Gpu.EnforcedPowerLimitWatts.Value:0}W" : "")
            : "-- W";

        string lockInfo = t.Gpu.LockedMaxClockMHz.HasValue ? $" • Kilit ≤{t.Gpu.LockedMaxClockMHz} MHz" : "";
        GpuSubText = $"Saat: {(t.Gpu.GraphicsClockMHz?.ToString() ?? "--")} MHz | Yük: {(t.Gpu.UtilizationPercent?.ToString() ?? "--")}%{lockInfo}";

        if (t.Fans.Count >= 1)
        {
            var f1 = t.Fans[0];
            Fan1NameText = $"{f1.Name} (0x{f1.FanId:X2})";
            Fan1RpmText = $"{f1.Rpm} RPM";
            Fan1Percent = f1.EstimatedPercent;
            Fan1SubText = $"Tahmini: %{f1.EstimatedPercent} | Boost: %{f1.Boost}";
        }

        if (t.Fans.Count >= 2)
        {
            var f2 = t.Fans[1];
            Fan2NameText = $"{f2.Name} (0x{f2.FanId:X2})";
            Fan2RpmText = $"{f2.Rpm} RPM";
            Fan2Percent = f2.EstimatedPercent;
            Fan2SubText = $"Tahmini: %{f2.EstimatedPercent} | Boost: %{f2.Boost}";
        }

        BatteryPercentText = t.Battery.ChargePercent.HasValue ? $"%{t.Battery.ChargePercent.Value}" : "--%";
        BatterySubText = t.Battery.PowerOnline
            ? (t.Battery.Charging ? "Adaptör • Şarj Oluyor" : "Adaptör • Limit Korumalı")
            : "Pil Modunda";

        // Live hardware detail panel values
        LiveBiosModeValue = biosLabel;
        LiveGameShiftValue = t.GameShiftActive ? "AKTİF (0xAB)" : "Kapalı";
        LiveCpuBoostValue = t.Cpu.ActiveBoostMode.HasValue
            ? AwccOpcodes.GetBoostModeName(t.Cpu.ActiveBoostMode.Value)
            : "--";
        LiveEppValue = $"P-Core: {(t.Cpu.ActiveEppPCore?.ToString() ?? "--")}%  |  E-Core: {(t.Cpu.ActiveEppECore?.ToString() ?? "--")}%";
        LiveTccValue = tccDisplay;
        LiveGpuLockValue = t.Gpu.LockedMaxClockMHz.HasValue
            ? $"Kilitli ≤ {t.Gpu.LockedMaxClockMHz.Value} MHz"
            : "Serbest (Max 3105 MHz)";
        LiveGpuPowerLimitValue = t.Gpu.EnforcedPowerLimitWatts.HasValue
            ? $"{t.Gpu.EnforcedPowerLimitWatts.Value:0} W (Anlık {(t.Gpu.PowerWatts?.ToString("0.0") ?? "--")} W)"
            : "-- W";
        LiveSafetyValue = t.Safety.StatusText;

        // Conflict banner
        DellConflictDetected = t.DellConflictDetected;
        if (t.DellConflictDetected)
        {
            string names = t.ConflictingDellServices is { Count: > 0 }
                ? string.Join(", ", t.ConflictingDellServices)
                : "DellTechHub";
            DellConflictBannerText = $"AWCC Çakışması Tespit Edildi ({names} çalışıyor — fan/termal profil üzerine yazabilir)";
        }

        // Safety banner (cached frozen brushes: zero allocations per tick)
        SafetyBannerText = t.Safety.StatusText;
        Brush targetBrush = (t.Safety.EmergencyOverrideActive || t.Safety.FailSafeBiosAutoActive)
            ? BrushSafetyDanger
            : t.Safety.FloorLockActive
                ? BrushSafetyFloor
                : BrushSafetyOk;

        if (!ReferenceEquals(SafetyBannerBrush, targetBrush))
            SafetyBannerBrush = targetBrush;

        TrayTooltip = $"G15 [{ProfileCatalog.GetDefinition(t.ActiveProfile).Name}] CPU:{CpuTempText} GPU:{GpuTempText}";
    }

    [RelayCommand]
    public async Task ApplyProfileAsync(ProfileId profileId)
    {
        var resp = await _ipc.ApplyProfileAsync(profileId);
        if (resp.Success)
        {
            ActiveProfile = resp.ActiveProfile ?? profileId;
            StatusFeedback = string.IsNullOrWhiteSpace(resp.Error)
                ? $"Profil uygulandı: {ProfileCatalog.GetDefinition(ActiveProfile).Name}"
                : $"Profil uygulandı ({ProfileCatalog.GetDefinition(ActiveProfile).Name}) — Uyarı: {resp.Error}";
            if (resp.Telemetry is not null) ApplyTelemetry(resp.Telemetry);
        }
        else
        {
            StatusFeedback = $"Hata: {resp.Error}";
        }
    }

    [RelayCommand]
    public async Task ToggleGModeAsync()
    {
        long nowTs = Stopwatch.GetTimestamp();
        if (_lastGModeToggleTimestamp != 0 && Stopwatch.GetElapsedTime(_lastGModeToggleTimestamp, nowTs) < HotkeyDebounceInterval)
            return;
        _lastGModeToggleTimestamp = nowTs;

        // Delegate atomically to service so LastNonGModeProfile is accurate even in --minimized mode
        var resp = await _ipc.ToggleGModeAsync();
        if (resp.Success)
        {
            if (resp.ActiveProfile.HasValue)
                ActiveProfile = resp.ActiveProfile.Value;
            StatusFeedback = $"G-Mode geçişi: {ProfileCatalog.GetDefinition(ActiveProfile).Name}";
            if (resp.Telemetry is not null) ApplyTelemetry(resp.Telemetry);
        }
        else
        {
            StatusFeedback = $"G-Mode geçiş hatası: {resp.Error}";
        }
    }

    [RelayCommand]
    public async Task SaveCustomSettingsAsync()
    {
        var custom = BuildCustomSettingsFromEditor();
        var resp = await _ipc.UpdateCustomSettingsAsync(custom, applyImmediately: true);
        if (resp.Success)
        {
            ActiveProfile = ProfileId.Custom;
            string modeInfo = custom.FanMode == CustomFanMode.FixedPercent
                ? $"Sabit Fan CPU %{custom.FixedCpuFanPercent} / GPU %{custom.FixedGpuFanPercent}"
                : "5 Noktalı Sıcaklık Eğrisi";
            StatusFeedback = $"Özel profil kaydedildi ve uygulandı ({modeInfo} + güvenlik tabanı aktif).";
            if (resp.Telemetry is not null) ApplyTelemetry(resp.Telemetry);
            RebuildProfileComparisonTable();
        }
        else
        {
            StatusFeedback = $"Özel ayar hatası: {resp.Error}";
        }
    }

    [RelayCommand]
    public void ResetCustomSettings()
    {
        LoadCustomSettingsIntoEditor(new CustomProfileSettings());
        StatusFeedback = "Özel ayarlar varsayılana sıfırlandı (uygulamak için Kaydet ve Uygula'ya basın).";
    }

    [RelayCommand]
    public async Task TriggerFailSafeAsync()
    {
        var resp = await _ipc.TriggerFailSafeAsync();
        StatusFeedback = resp.Success
            ? "Fail-Safe uygulandı: BIOS Auto (0xA0) + GPU saat kilidi serbest."
            : $"Fail-Safe hatası: {resp.Error}";
        if (resp.Telemetry is not null) ApplyTelemetry(resp.Telemetry);
    }

    [RelayCommand]
    public async Task RefreshDellServicesAsync()
    {
        var resp = await _ipc.GetDellServiceStatusAsync();
        if (resp.Success && resp.DellServices is not null)
        {
            ApplyDellServicesSnapshot(resp.DellServices);
        }
        else
        {
            DellServicesSummary = resp.Error ?? "Servis durumu alınamadı.";
        }
    }

    [RelayCommand]
    public async Task DisableConflictingDellServicesAsync()
    {
        if (DellServiceActionBusy) return;
        DellServiceActionBusy = true;
        StatusFeedback = "Çakışan Dell/AWCC servisleri durduruluyor ve devre dışı bırakılıyor...";
        try
        {
            var resp = await _ipc.DisableConflictingDellServicesAsync();
            if (resp.DellServices is not null) ApplyDellServicesSnapshot(resp.DellServices);
            if (resp.Telemetry is not null) ApplyTelemetry(resp.Telemetry);
            StatusFeedback = resp.Success
                ? "Çakışan Dell/AWCC servisleri devre dışı bırakıldı (Intel ipfsvc/dptftcs korundu)."
                : $"Servis devre dışı uyarısı: {resp.Error}";
        }
        finally
        {
            DellServiceActionBusy = false;
        }
    }

    [RelayCommand]
    public async Task RestoreDellServicesAsync()
    {
        if (DellServiceActionBusy) return;
        DellServiceActionBusy = true;
        StatusFeedback = "Dell/AWCC servisleri geri açılıyor...";
        try
        {
            var resp = await _ipc.RestoreDellServicesAsync();
            if (resp.DellServices is not null) ApplyDellServicesSnapshot(resp.DellServices);
            if (resp.Telemetry is not null) ApplyTelemetry(resp.Telemetry);
            StatusFeedback = resp.Success
                ? "Dell/AWCC servisleri geri yüklendi."
                : $"Servis geri açma uyarısı: {resp.Error}";
        }
        finally
        {
            DellServiceActionBusy = false;
        }
    }

    private void ApplyDellServicesSnapshot(DellServicesSnapshot snap)
    {
        DellServicesSummary = snap.Summary;
        DellConflictDetected = snap.AnyConflictRunning;

        DellServicesList.Clear();
        foreach (var s in snap.Services)
        {
            (string text, Brush brush) = s.State switch
            {
                DellServiceState.Running => ("Çalışıyor", BrushSvcRunning),
                DellServiceState.Disabled => ("Devre Dışı", BrushSvcDisabled),
                DellServiceState.Stopped => ("Durduruldu", BrushSvcStopped),
                DellServiceState.NotInstalled => ("Kurulu Değil", BrushSvcUnknown),
                _ => ("Bilinmiyor", BrushSvcUnknown)
            };

            DellServicesList.Add(new DellServiceDisplayItem(
                s.ServiceName,
                s.DisplayName,
                text,
                s.StartType,
                brush,
                s.IsPrimaryConflict));
        }
    }

    private CustomProfileSettings BuildCustomSettingsFromEditor() => new CustomProfileSettings
    {
        BiosThermalMode = CustomBiosMode,
        CpuBoostMode = CustomBoostMode,
        EppPCore = CustomEppP,
        EppECore = CustomEppE,
        CpuMaxFreqMHz = CustomCpuMaxFreq,
        GpuMaxClockMHz = CustomGpuClockLockEnabled ? CustomGpuMaxClock : null,
        TccOffsetC = CustomTccOffset,
        FanMode = CustomFanMode,
        FixedCpuFanPercent = FixedCpuFanPercent,
        FixedGpuFanPercent = SyncFixedFans ? FixedCpuFanPercent : FixedGpuFanPercent,
        SyncFixedFans = SyncFixedFans,
        FanCurve =
        [
            new(40, Curve40),
            new(55, Curve55),
            new(70, Curve70),
            new(80, Curve80),
            new(90, Curve90)
        ]
    }.Normalize();

    private void LoadCustomSettingsIntoEditor(CustomProfileSettings c)
    {
        _suppressCurveRebuild = true;
        var norm = c.Normalize();
        CustomBiosMode = norm.BiosThermalMode;
        CustomBoostMode = norm.CpuBoostMode;
        CustomEppP = norm.EppPCore;
        CustomEppE = norm.EppECore;
        CustomCpuMaxFreq = norm.CpuMaxFreqMHz;
        CustomGpuClockLockEnabled = norm.GpuMaxClockMHz.HasValue;
        CustomGpuMaxClock = norm.GpuMaxClockMHz ?? 2100;
        CustomTccOffset = norm.TccOffsetC;

        CustomFanMode = norm.FanMode;
        SyncFixedFans = norm.SyncFixedFans;
        FixedCpuFanPercent = norm.FixedCpuFanPercent;
        FixedGpuFanPercent = norm.FixedGpuFanPercent;

        Curve40 = ThermalSafetyEngine.EvaluateCurve(norm.FanCurve, 40);
        Curve55 = ThermalSafetyEngine.EvaluateCurve(norm.FanCurve, 55);
        Curve70 = ThermalSafetyEngine.EvaluateCurve(norm.FanCurve, 70);
        Curve80 = ThermalSafetyEngine.EvaluateCurve(norm.FanCurve, 80);
        Curve90 = ThermalSafetyEngine.EvaluateCurve(norm.FanCurve, 90);
        _suppressCurveRebuild = false;

        OnPropertyChanged(nameof(CustomTccLabel));
        OnPropertyChanged(nameof(IsCustomFanCurveMode));
        OnPropertyChanged(nameof(IsCustomFanFixedMode));
        OnPropertyChanged(nameof(CanEditGpuFixedFan));
        RebuildCurvePreview();
        RebuildProfileComparisonTable();
    }

    private void RebuildProfileComparisonTable()
    {
        if (_suppressCurveRebuild) return;

        var custom = BuildCustomSettingsFromEditor();
        var ids = new[]
        {
            ProfileId.PowerSaver,
            ProfileId.Balanced,
            ProfileId.Performance,
            ProfileId.UltraGMode,
            ProfileId.Custom
        };

        ProfileComparisonRows.Clear();
        foreach (var id in ids)
        {
            var d = ProfileCatalog.GetDefinition(id, custom);
            string biosText = id == ProfileId.PowerSaver
                ? "0xA5 (fallback 0xA3)"
                : AwccOpcodes.GetModeName(d.PreferredBiosMode);

            string fanText = id switch
            {
                ProfileId.PowerSaver => "Sessiz BIOS eğrisi",
                ProfileId.Balanced => "BIOS Otomatik",
                ProfileId.Performance => "Akıllı Performans (ömrü korur)",
                ProfileId.UltraGMode => "%100 Maksimum (GameShift)",
                ProfileId.Custom => !d.UseCustomFanCurve
                    ? "Seçili BIOS Modu"
                    : custom.FanMode == CustomFanMode.FixedPercent
                        ? $"Sabit CPU %{custom.FixedCpuFanPercent} / GPU %{custom.FixedGpuFanPercent} + Taban"
                        : "Özel Eğri + Taban Kilidi",
                _ => "BIOS Otomatik"
            };

            string tccText = d.TccOffsetC.HasValue
                ? $"{AwccOpcodes.ComputeTccCeilingC(d.TccOffsetC.Value)}°C (-{d.TccOffsetC.Value})"
                : "100°C (Vars.)";

            string gpuText = d.GpuMaxClockMHz.HasValue
                ? $"≤ {d.GpuMaxClockMHz.Value} MHz"
                : id == ProfileId.UltraGMode ? "Serbest (140W Max)" : "Serbest (140W Açık)";

            ProfileComparisonRows.Add(new ProfileComparisonRow(
                Id: id,
                Name: d.Name,
                BiosMode: biosText,
                FanBehavior: fanText,
                CpuBoost: AwccOpcodes.GetBoostModeName(d.CpuBoostMode),
                EppPair: $"{d.EppPCore}% / {d.EppECore}%",
                TccCeiling: tccText,
                GpuLimit: gpuText,
                IsActive: ActiveProfile == id));
        }
    }

    private void RebuildCurvePreview()
    {
        if (_suppressCurveRebuild) return;

        const double plotWidth = 364.0;
        const double padTop = 18.0;
        const double plotHeight = 144.0;

        static double MapX(int tempC) => Math.Clamp((tempC - 40.0) / 60.0, 0.0, 1.0) * plotWidth;
        static double MapY(int pct) => padTop + (1.0 - Math.Clamp(pct, 0, 100) / 100.0) * plotHeight;

        var rawCurve = new List<FanCurvePoint>
        {
            new(40, Curve40), new(55, Curve55), new(70, Curve70), new(80, Curve80), new(90, Curve90)
        };

        var userPts = new PointCollection();
        var effPts = new PointCollection();
        var floorPts = new PointCollection();

        for (int t = 40; t <= 100; t += 5)
        {
            int userPct = ThermalSafetyEngine.EvaluateCurve(rawCurve, t);
            int floorPct = t >= 93 ? 100 : ThermalSafetyEngine.GetMandatoryFloorPercent(t);
            int effPct = Math.Max(userPct, floorPct);

            userPts.Add(new Point(MapX(t), MapY(userPct)));
            effPts.Add(new Point(MapX(t), MapY(effPct)));
            floorPts.Add(new Point(MapX(t), MapY(floorPct)));
        }

        UserCurvePoints = userPts;
        EffectiveCurvePoints = effPts;
        SafetyFloorPoints = floorPts;
    }
}
