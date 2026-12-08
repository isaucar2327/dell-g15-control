using System.Text.Json;
using G15Control.Core.Config;
using G15Control.Core.Constants;
using G15Control.Core.Models;
using G15Control.Core.Safety;
using G15Control.Service.Hardware;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace G15Control.Service.Services;

public sealed class ControlEngine : IDisposable
{
    private static readonly string DefaultSettingsDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "G15Control");
    private static readonly string DefaultSettingsPath = Path.Combine(DefaultSettingsDir, "settings.json");
    private static readonly TimeSpan CustomBoostRefreshInterval = TimeSpan.FromSeconds(5);

    private readonly ILogger<ControlEngine> _logger;
    private readonly IAwccWmiClient _wmi;
    private readonly INvmlClient _nvml;
    private readonly IPowerPlanController _power;
    private readonly IPdhCpuAndBatteryMonitor _pdh;
    private readonly IDellServiceController _dellServices;
    private readonly Func<TimeSpan> _monotonicClock;
    private readonly ThermalSafetyEngine _safety;
    private readonly string _settingsPath;
    private readonly object _stateLock = new();

    private ServicePersistedSettings _settings = new();
    private TelemetrySnapshot _latestSnapshot;
    private DellServicesSnapshot _cachedDellServices = new([], false, "Kontrol edilmedi");
    private TimeSpan _lastDellCheckMono = TimeSpan.MinValue;
    private bool _wasEmergencyActive;
    private bool _wasFailSafeActive;
    private bool _pendingHardwareApply;
    private bool _shutdownFailSafeApplied;
    private int? _lastAppliedCustomCpuBoost;
    private int? _lastAppliedCustomGpuBoost;
    private TimeSpan _lastCustomBoostSentMono = TimeSpan.MinValue;
    private byte? _lastObservedBiosMode;
    private bool? _lastObservedGameShift;

    [ActivatorUtilitiesConstructor]
    public ControlEngine(
        ILogger<ControlEngine> logger,
        IAwccWmiClient wmi,
        INvmlClient nvml,
        IPowerPlanController power,
        IPdhCpuAndBatteryMonitor pdh,
        IDellServiceController dellServices)
        : this(logger, wmi, nvml, power, pdh, dellServices, ThermalSafetyEngine.CreateStopwatchClock(), DefaultSettingsPath)
    {
    }

    public ControlEngine(
        ILogger<ControlEngine> logger,
        IAwccWmiClient wmi,
        INvmlClient nvml,
        IPowerPlanController power,
        IPdhCpuAndBatteryMonitor pdh,
        IDellServiceController dellServices,
        Func<TimeSpan> monotonicClock,
        string? settingsPath = null)
    {
        _logger = logger;
        _wmi = wmi;
        _nvml = nvml;
        _power = power;
        _pdh = pdh;
        _dellServices = dellServices;
        _monotonicClock = monotonicClock;
        _safety = new ThermalSafetyEngine(monotonicClock);
        _settingsPath = string.IsNullOrWhiteSpace(settingsPath) ? DefaultSettingsPath : settingsPath;

        _latestSnapshot = CreateEmptySnapshot();
    }

    public void Initialize()
    {
        LoadSettings();

        var wmiDisc = _wmi.InitializeAndDiscover();
        bool nvmlOk = _nvml.Initialize();
        RefreshDellServicesOutsideLock(force: true);

        ProfileId startupProfile = ProfileCatalog.ResolveStartupProfile(_settings.ActiveProfile);
        if (startupProfile != _settings.ActiveProfile)
        {
            _logger.LogInformation(
                "Son profil {Prev} (G-Mode) idi -> açılış güvenliği için {Next} profiline geçiliyor.",
                _settings.ActiveProfile, startupProfile);
        }

        _logger.LogInformation(
            "ControlEngine başlatıldı. WMI={Wmi}, NVML={Nvml} ({Gpu}), Başlangıç Profili={Profile}",
            wmiDisc.WmiAvailable, nvmlOk, _nvml.GpuName, startupProfile);

        // Automatically restore persisted profile (or Balanced if UltraGMode) across reboot.
        // If WMI/NVML is not ready yet at early boot, mark pending so first healthy tick re-applies it.
        var (ok, _) = ApplyProfileInternal(startupProfile, persist: startupProfile != _settings.ActiveProfile, isStartupRestore: true);
        if (!ok)
        {
            lock (_stateLock)
            {
                _settings = _settings with { ActiveProfile = startupProfile };
                _pendingHardwareApply = true;
            }
        }

        TickSafetyAndTelemetry();
    }

    public HardwareDiscovery GetDiscovery()
    {
        var d = _wmi.Discovery;
        return d with { NvmlAvailable = _nvml.IsAvailable, GpuName = _nvml.GpuName };
    }

    public ServicePersistedSettings GetSettings()
    {
        lock (_stateLock) return _settings;
    }

    public TelemetrySnapshot GetLatestTelemetry()
    {
        lock (_stateLock) return _latestSnapshot;
    }

    public DellServicesSnapshot GetDellServicesStatus()
    {
        // Execute SCM query OUTSIDE _stateLock so thermal safety ticks are never blocked
        var snap = _dellServices.GetStatus();
        lock (_stateLock)
        {
            _cachedDellServices = snap;
            _lastDellCheckMono = _monotonicClock();
            UpdateConflictFlagInSnapshotNoLock();
            return _cachedDellServices;
        }
    }

    public (bool Success, string? Error, DellServicesSnapshot Snapshot) DisableConflictingDellServices()
    {
        // Execute potentially slow SCM Stop + WaitForStatus OUTSIDE _stateLock
        var result = _dellServices.DisableConflictingServices();
        lock (_stateLock)
        {
            _cachedDellServices = result.Snapshot;
            _lastDellCheckMono = _monotonicClock();
            UpdateConflictFlagInSnapshotNoLock();
            return result;
        }
    }

    public (bool Success, string? Error, DellServicesSnapshot Snapshot) RestoreDellServices()
    {
        // Execute potentially slow SCM Start + WaitForStatus OUTSIDE _stateLock
        var result = _dellServices.RestoreServices();
        lock (_stateLock)
        {
            _cachedDellServices = result.Snapshot;
            _lastDellCheckMono = _monotonicClock();
            UpdateConflictFlagInSnapshotNoLock();
            return result;
        }
    }

    public (bool Success, string? Error) ApplyProfile(ProfileId profileId, bool persist = true)
        => ApplyProfileInternal(profileId, persist, isStartupRestore: false);

    public (bool Success, string? Error) ToggleGMode()
    {
        lock (_stateLock)
        {
            ProfileId target = ProfileCatalog.ResolveGModeToggleTarget(_settings.ActiveProfile, _settings.LastNonGModeProfile);
            return ApplyProfileNoLock(target, persist: true, isStartupRestore: false);
        }
    }

    public (bool Success, string? Error) UpdateCustomSettings(CustomProfileSettings newSettings, bool applyImmediately)
    {
        lock (_stateLock)
        {
            var normalized = newSettings.Normalize();
            _settings = _settings with { CustomSettings = normalized };
            SaveSettings();

            if (applyImmediately || _settings.ActiveProfile == ProfileId.Custom)
                return ApplyProfileNoLock(ProfileId.Custom, persist: true, isStartupRestore: false);

            return (true, null);
        }
    }

    public void TickSafetyAndTelemetry()
    {
        // Refresh Dell service conflict status OUTSIDE _stateLock so SCM calls never stall safety loop
        RefreshDellServicesOutsideLock(force: false);

        lock (_stateLock)
        {
            TimeSpan nowMono = _monotonicClock();
            var nowUtc = DateTimeOffset.UtcNow;
            var wmiRead = _wmi.ReadTelemetry();
            var gpuRead = _nvml.ReadTelemetry();
            var (effGHz, utilPct, baseMHz) = _pdh.ReadCpuMetrics();
            var battery = _pdh.ReadBattery();
            var liveCpuPower = _power.ReadActiveCpuPowerSettings(battery.PowerOnline);

            if (wmiRead.ActiveMode.HasValue)
                _lastObservedBiosMode = wmiRead.ActiveMode.Value;

            // If startup or earlier ApplyProfile could not talk to WMI/NVML, re-apply once hardware comes online
            if (_pendingHardwareApply && wmiRead.WmiOk)
            {
                _logger.LogInformation("WMI hazır oldu; bekleyen profil ({Profile}) otomatik uygulanıyor.", _settings.ActiveProfile);
                var (reapplied, _) = ApplyProfileNoLock(_settings.ActiveProfile, persist: false, isStartupRestore: false);
                if (reapplied)
                    _pendingHardwareApply = false;
            }

            // Detect external hardware GameShift toggle (e.g. EC/BIOS G-Key change) when safety locks are idle
            if (!_safety.IsEmergencyActive && !_safety.IsFailSafeActive && wmiRead.WmiOk)
            {
                if (_lastObservedGameShift.HasValue && _lastObservedGameShift.Value != wmiRead.GameShiftActive)
                {
                    if (wmiRead.GameShiftActive && _settings.ActiveProfile != ProfileId.UltraGMode)
                    {
                        _logger.LogInformation("Donanım GameShift etkinleşti -> Ultra/G-Mode senkronize ediliyor (önceki: {Prev}).", _settings.ActiveProfile);
                        ApplyProfileNoLock(ProfileId.UltraGMode, persist: true, isStartupRestore: false);
                    }
                    else if (!wmiRead.GameShiftActive && _settings.ActiveProfile == ProfileId.UltraGMode)
                    {
                        ProfileId returnTarget = ProfileCatalog.ResolveGModeToggleTarget(ProfileId.UltraGMode, _settings.LastNonGModeProfile);
                        _logger.LogInformation("Donanım GameShift kapandı -> önceki profile ({Target}) dönülüyor.", returnTarget);
                        ApplyProfileNoLock(returnTarget, persist: true, isStartupRestore: false);
                    }
                }

                _lastObservedGameShift = wmiRead.GameShiftActive;
            }

            // Bulgu #2a: Optimus/D3Cold sleep & WMI GPU fallback — never trigger false NVML fail-safe when WMI 0x106 is valid or dGPU is asleep
            int? effectiveGpuTemp = gpuRead.TemperatureC ?? wmiRead.GpuTempC;
            bool gpuSensorOk = gpuRead.IsAvailable || wmiRead.GpuTempC.HasValue;
            if (!gpuSensorOk && _nvml.IsDeviceAsleep && wmiRead.WmiOk)
            {
                // dGPU powered down in Optimus D3Cold sleep; treat as safe idle rather than sensor outage
                gpuSensorOk = true;
                effectiveGpuTemp ??= 35;
            }

            var custom = _settings.CustomSettings;
            bool isCustomManual = _settings.ActiveProfile == ProfileId.Custom
                                  && custom.BiosThermalMode == AwccOpcodes.ModeManual;

            var decision = _safety.Evaluate(new ThermalSafetyInput(
                NowUtc: nowUtc,
                ActiveProfile: _settings.ActiveProfile,
                CpuTempC: wmiRead.CpuTempC,
                GpuTempC: effectiveGpuTemp,
                WmiReadOk: wmiRead.WmiOk,
                NvmlReadOk: gpuSensorOk,
                CustomFanCurve: custom.FanCurve,
                CustomManualFanMode: isCustomManual,
                MonotonicNow: nowMono,
                CustomFanMode: custom.FanMode,
                FixedCpuFanPercent: custom.FixedCpuFanPercent,
                FixedGpuFanPercent: custom.FixedGpuFanPercent,
                SyncFixedFans: custom.SyncFixedFans));

            if (decision.FailSafeBiosAuto)
            {
                if (!_wasFailSafeActive)
                {
                    _logger.LogCritical("FAIL-SAFE TETİKLENDİ: {Reason}", decision.Reason);
                    ApplyFailSafeInternal();
                    _wasFailSafeActive = true;
                    _wasEmergencyActive = false;
                }
            }
            else if (decision.EmergencyOverrideActive)
            {
                _wasFailSafeActive = false;
                bool hardwareDrifted = wmiRead.WmiOk
                                       && (wmiRead.ActiveMode != AwccOpcodes.ModeGMode || !wmiRead.GameShiftActive);
                if (!_wasEmergencyActive || hardwareDrifted)
                {
                    _logger.LogWarning("ACİL SOĞUTMA ZORLANIYOR: {Reason}", decision.Reason);
                    bool mOk = _wmi.SetThermalMode(AwccOpcodes.ModeGMode);
                    bool gsOk = _wmi.SetGameShift(true);
                    _wasEmergencyActive = mOk && gsOk;
                    if (_wasEmergencyActive)
                    {
                        _lastObservedBiosMode = AwccOpcodes.ModeGMode;
                        _lastObservedGameShift = true;
                    }
                }
            }
            else
            {
                if (_wasEmergencyActive || _wasFailSafeActive)
                {
                    _logger.LogInformation("Güvenlik kilidi serbest kaldı; aktif profil ({Profile}) geri yükleniyor.", _settings.ActiveProfile);
                    _wasEmergencyActive = false;
                    _wasFailSafeActive = false;
                    ApplyProfileNoLock(_settings.ActiveProfile, persist: false, isStartupRestore: false);
                }

                if (isCustomManual
                    && decision.TargetCustomCpuFanPercent.HasValue
                    && decision.TargetCustomGpuFanPercent.HasValue
                    && wmiRead.WmiOk)
                {
                    // Only send 0x00 if BIOS active mode is not already 0x00
                    if (wmiRead.ActiveMode != AwccOpcodes.ModeManual)
                    {
                        if (_wmi.SetThermalMode(AwccOpcodes.ModeManual))
                            _lastObservedBiosMode = AwccOpcodes.ModeManual;
                    }

                    int cpuTarget = decision.TargetCustomCpuFanPercent.Value;
                    int gpuTarget = decision.TargetCustomGpuFanPercent.Value;
                    bool valuesChanged = _lastAppliedCustomCpuBoost != cpuTarget || _lastAppliedCustomGpuBoost != gpuTarget;
                    bool periodicRefreshDue = _lastCustomBoostSentMono == TimeSpan.MinValue
                                              || (nowMono - _lastCustomBoostSentMono) >= CustomBoostRefreshInterval;

                    if (valuesChanged || periodicRefreshDue)
                    {
                        if (_wmi.SetFanBoostPerFan(cpuTarget, gpuTarget))
                        {
                            _lastAppliedCustomCpuBoost = cpuTarget;
                            _lastAppliedCustomGpuBoost = gpuTarget;
                            _lastCustomBoostSentMono = nowMono;
                        }
                    }
                }
            }

            var safetyStatus = new SafetyStatus(
                FloorLockActive: decision.FloorLockActive,
                EnforcedFloorPercent: decision.MandatoryFloorPercent,
                EmergencyOverrideActive: decision.EmergencyOverrideActive,
                FailSafeBiosAutoActive: decision.FailSafeBiosAuto,
                StatusText: decision.Reason);

            var runningConflicts = _cachedDellServices.Services
                .Where(s => s.IsPrimaryConflict && s.State == DellServiceState.Running)
                .Select(s => s.ServiceName)
                .ToList();

            _latestSnapshot = new TelemetrySnapshot(
                TimestampUtc: nowUtc,
                ActiveProfile: _settings.ActiveProfile,
                ActiveBiosMode: wmiRead.ActiveMode,
                GameShiftActive: wmiRead.GameShiftActive,
                Cpu: new CpuTelemetry(
                    TemperatureC: wmiRead.CpuTempC,
                    EffectiveClockGHz: effGHz,
                    UtilizationPercent: utilPct,
                    BaseClockMHz: baseMHz,
                    TccOffsetC: wmiRead.TccOffsetC,
                    TccSupported: wmiRead.TccSupported,
                    ActiveBoostMode: liveCpuPower.BoostMode,
                    ActiveEppPCore: liveCpuPower.EppPCore,
                    ActiveEppECore: liveCpuPower.EppECore,
                    ActiveCpuMaxFreqMHz: liveCpuPower.MaxFreqMHz),
                Gpu: gpuRead,
                Fans: wmiRead.Fans,
                Sensors: wmiRead.Sensors,
                Battery: battery,
                Safety: safetyStatus,
                ServiceHealthy: wmiRead.WmiOk || gpuRead.IsAvailable,
                LastWarning: wmiRead.Error,
                DellConflictDetected: runningConflicts.Count > 0,
                ConflictingDellServices: runningConflicts);
        }
    }

    public void TriggerManualFailSafe()
    {
        lock (_stateLock)
        {
            _logger.LogWarning("Manuel Fail-Safe istendi -> BIOS Auto (0xA0) + GPU saat kilidi sıfırlama.");
            _safety.Reset();
            _wasEmergencyActive = false;
            _wasFailSafeActive = false;
            ApplyFailSafeInternal();
            _settings = _settings with
            {
                ActiveProfile = ProfileId.Balanced,
                LastNonGModeProfile = ProfileId.Balanced
            };
            _lastObservedBiosMode = AwccOpcodes.ModeBalanced;
            _lastObservedGameShift = false;
            SaveSettings();
        }
    }

    public void ApplyShutdownFailSafe()
    {
        bool lockTaken = false;
        try
        {
            Monitor.TryEnter(_stateLock, TimeSpan.FromSeconds(3), ref lockTaken);
            if (_shutdownFailSafeApplied)
                return;

            _logger.LogWarning("Servis kapanış Fail-Safe uygulanıyor -> BIOS Auto (0xA0) + GPU saat kilidi sıfırlama.");
            ApplyFailSafeInternal();
            _shutdownFailSafeApplied = true;
        }
        finally
        {
            if (lockTaken)
                Monitor.Exit(_stateLock);
        }
    }

    private (bool Success, string? Error) ApplyProfileInternal(ProfileId profileId, bool persist, bool isStartupRestore)
    {
        lock (_stateLock)
        {
            return ApplyProfileNoLock(profileId, persist, isStartupRestore);
        }
    }

    private (bool Success, string? Error) ApplyProfileNoLock(ProfileId profileId, bool persist, bool isStartupRestore)
    {
        try
        {
            if (_safety.IsEmergencyActive && profileId != ProfileId.UltraGMode)
            {
                return (false, "Acil %100 soğutma kilidi aktifken (CPU<=82°C ve GPU<=74°C olana dek) profil düşürülemez.");
            }

            var custom = _settings.CustomSettings.Normalize();
            var def = ProfileCatalog.GetDefinition(profileId, custom);
            byte resolvedMode = ProfileCatalog.ResolveBiosMode(def, _wmi.Discovery.SupportedModes);
            var warnings = new List<string>();

            // 1. Apply Windows CPU Power Plan settings (PowrProf.dll)
            if (!_power.ApplyCpuPowerSettings(def.CpuBoostMode, def.EppPCore, def.EppECore, def.CpuMaxFreqMHz))
                warnings.Add("PowrProf CPU güç planı tam uygulanamadı.");

            // 2. Apply NVIDIA RTX 4050 clock ceiling or unlock
            if (def.GpuMaxClockMHz.HasValue)
            {
                if (!_nvml.TrySetLockedGraphicsClock(def.GpuMaxClockMHz.Value))
                    warnings.Add($"NVML GPU saat kilidi ({def.GpuMaxClockMHz.Value} MHz) uygulanamadı.");
            }
            else
            {
                if (_nvml.IsAvailable && !_nvml.TryResetLockedGraphicsClock())
                    warnings.Add("NVML GPU saat kilidi sıfırlanamadı.");
            }

            // 3. Apply Dell AWCC WMI thermal mode + GameShift + TCC offset
            if (!_wmi.Discovery.WmiAvailable)
            {
                _pendingHardwareApply = true;
                string msg = "AWCC WMI oturumu hazır değil; donanım hazır olduğunda otomatik uygulanacak.";
                _logger.LogWarning("{Msg} (Hedef profil: {Profile})", msg, profileId);
                return (false, msg);
            }

            bool wmiOk;
            if (def.EnableGameShift)
            {
                bool modeOk = _wmi.SetThermalMode(AwccOpcodes.ModeGMode);
                bool gsOk = _wmi.SetGameShift(true);
                wmiOk = modeOk && gsOk;
            }
            else
            {
                bool gsOk = _wmi.SetGameShift(false);
                bool modeOk = resolvedMode == AwccOpcodes.ModeManual && _lastObservedBiosMode == AwccOpcodes.ModeManual
                    ? true
                    : _wmi.SetThermalMode(resolvedMode);
                wmiOk = gsOk && modeOk;
            }

            if (!wmiOk)
            {
                _pendingHardwareApply = true;
                string err = $"BIOS termal modu (0x{resolvedMode:X2}) veya GameShift uygulanamadı.";
                _logger.LogWarning("Profil donanım hatası ({Profile}): {Err}", profileId, err);
                return (false, err);
            }

            if (def.TccOffsetC.HasValue)
                _wmi.TrySetTccOffset(def.TccOffsetC.Value);

            _lastObservedBiosMode = def.EnableGameShift ? AwccOpcodes.ModeGMode : resolvedMode;
            _lastObservedGameShift = def.EnableGameShift;
            _lastAppliedCustomCpuBoost = null;
            _lastAppliedCustomGpuBoost = null;
            _lastCustomBoostSentMono = TimeSpan.MinValue;
            _pendingHardwareApply = false;

            // Immediately apply custom manual fan boost (with mandatory safety floor) on profile switch
            if (def.UseCustomFanCurve)
            {
                int currentMax = Math.Max(_latestSnapshot.Cpu.TemperatureC ?? 0, _latestSnapshot.Gpu.TemperatureC ?? 0);
                int floorPct = ThermalSafetyEngine.GetMandatoryFloorPercent(currentMax);
                int reqCpu = custom.FanMode == CustomFanMode.FixedPercent
                    ? custom.FixedCpuFanPercent
                    : ThermalSafetyEngine.EvaluateCurve(custom.FanCurve, currentMax);
                int reqGpu = custom.FanMode == CustomFanMode.FixedPercent
                    ? (custom.SyncFixedFans ? custom.FixedCpuFanPercent : custom.FixedGpuFanPercent)
                    : reqCpu;

                int cpuTarget = Math.Max(reqCpu, floorPct);
                int gpuTarget = Math.Max(reqGpu, floorPct);
                if (_wmi.SetFanBoostPerFan(cpuTarget, gpuTarget))
                {
                    _lastAppliedCustomCpuBoost = cpuTarget;
                    _lastAppliedCustomGpuBoost = gpuTarget;
                    _lastCustomBoostSentMono = _monotonicClock();
                }
            }

            ProfileId nextLastNonGMode = profileId == ProfileId.UltraGMode
                ? (_settings.ActiveProfile != ProfileId.UltraGMode ? _settings.ActiveProfile : _settings.LastNonGModeProfile)
                : profileId;

            if (nextLastNonGMode == ProfileId.UltraGMode)
                nextLastNonGMode = ProfileId.Balanced;

            _settings = _settings with
            {
                ActiveProfile = profileId,
                LastNonGModeProfile = nextLastNonGMode
            };

            if (persist)
                SaveSettings();

            _logger.LogInformation("Profil uygulandı: {Profile} (BIOS=0x{Mode:X2}, G-Mode={Gs}, TCC=-{Tcc}°C, Warnings={WarnCount})",
                profileId, resolvedMode, def.EnableGameShift, def.TccOffsetC ?? 0, warnings.Count);

            if (warnings.Count > 0 && !isStartupRestore)
                return (true, string.Join(" ", warnings));

            return (true, null);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Profil uygulama hatası: {Profile}", profileId);
            return (false, ex.Message);
        }
    }

    private void RefreshDellServicesOutsideLock(bool force)
    {
        TimeSpan nowMono = _monotonicClock();
        lock (_stateLock)
        {
            if (!force && _lastDellCheckMono != TimeSpan.MinValue && (nowMono - _lastDellCheckMono) < TimeSpan.FromSeconds(5))
                return;
        }

        var snap = _dellServices.GetStatus();
        lock (_stateLock)
        {
            _cachedDellServices = snap;
            _lastDellCheckMono = nowMono;
        }
    }

    private void UpdateConflictFlagInSnapshotNoLock()
    {
        var runningConflicts = _cachedDellServices.Services
            .Where(s => s.IsPrimaryConflict && s.State == DellServiceState.Running)
            .Select(s => s.ServiceName)
            .ToList();

        _latestSnapshot = _latestSnapshot with
        {
            DellConflictDetected = runningConflicts.Count > 0,
            ConflictingDellServices = runningConflicts
        };
    }

    private void ApplyFailSafeInternal()
    {
        _wmi.RestoreBiosAutoFailSafe();
        _nvml.TryResetLockedGraphicsClock();
        _power.ApplyCpuPowerSettings(boostMode: 4, eppPCore: 45, eppECore: 50, cpuMaxFreqMHz: 0);
        _lastAppliedCustomCpuBoost = null;
        _lastAppliedCustomGpuBoost = null;
        _lastCustomBoostSentMono = TimeSpan.MinValue;
    }

    private void LoadSettings()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                string json = File.ReadAllText(_settingsPath);
                var loaded = JsonSerializer.Deserialize<ServicePersistedSettings>(json, Core.Ipc.IpcProtocol.JsonOptions);
                if (loaded is not null)
                {
                    ProfileId lastNonG = loaded.LastNonGModeProfile == ProfileId.UltraGMode
                        ? ProfileId.Balanced
                        : loaded.LastNonGModeProfile;
                    _settings = loaded with
                    {
                        LastNonGModeProfile = lastNonG,
                        CustomSettings = (loaded.CustomSettings ?? new CustomProfileSettings()).Normalize()
                    };
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Ayarlar okunamadı; varsayılan Dengeli profil kullanılacak.");
        }

        _settings = new ServicePersistedSettings();
    }

    private void SaveSettings()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_settingsPath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            string json = JsonSerializer.Serialize(_settings, Core.Ipc.IpcProtocol.JsonOptions);
            string tmpPath = _settingsPath + ".tmp";
            File.WriteAllText(tmpPath, json);
            File.Move(tmpPath, _settingsPath, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Ayarlar kaydedilemedi: {Path}", _settingsPath);
        }
    }

    private static TelemetrySnapshot CreateEmptySnapshot() => new(
        TimestampUtc: DateTimeOffset.UtcNow,
        ActiveProfile: ProfileId.Balanced,
        ActiveBiosMode: null,
        GameShiftActive: false,
        Cpu: new CpuTelemetry(null, 0, 0, 2400, null),
        Gpu: new GpuTelemetry("NVIDIA GeForce RTX 4050 Laptop GPU", null, null, null, null, null, null, null, false),
        Fans: [],
        Sensors: [],
        Battery: new BatteryTelemetry(null, false, false, false, null, null),
        Safety: new SafetyStatus(false, null, false, false, "Başlatılıyor"),
        ServiceHealthy: false,
        LastWarning: null,
        DellConflictDetected: false,
        ConflictingDellServices: []);

    public void Dispose()
    {
        _wmi.Dispose();
        _nvml.Dispose();
        _pdh.Dispose();
    }
}
