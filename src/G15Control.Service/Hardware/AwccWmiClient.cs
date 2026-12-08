using G15Control.Core.Constants;
using G15Control.Core.Models;
using G15Control.Core.Safety;
using Microsoft.Extensions.Logging;
using Microsoft.Management.Infrastructure;

namespace G15Control.Service.Hardware;

public sealed record AwccReadResult(
    bool WmiOk,
    List<FanTelemetry> Fans,
    List<SensorTelemetry> Sensors,
    byte? ActiveMode,
    bool GameShiftActive,
    int? CpuTempC,
    int? GpuTempC,
    int? TccOffsetC,
    bool TccSupported,
    string? Error);

public sealed class AwccWmiClient : IAwccWmiClient
{
    private readonly ILogger<AwccWmiClient> _logger;
    private readonly object _lock = new();
    private readonly Dictionary<uint, int> _maxRpmObserved = new();
    private readonly Dictionary<uint, bool> _fanNativePctSupported = new();

    private CimSession? _session;
    private CimInstance? _awccInstance;
    private HardwareDiscovery _discovery = new(false, 0, [], [], [], false, "Bilinmiyor", false, "Başlatılmadı");
    private int? _lastAppliedTccOffset;
    private bool _disposed;

    public AwccWmiClient(ILogger<AwccWmiClient> logger)
    {
        _logger = logger;
    }

    public HardwareDiscovery Discovery
    {
        get { lock (_lock) return _discovery; }
    }

    public HardwareDiscovery InitializeAndDiscover()
    {
        lock (_lock)
        {
            if (_disposed)
                return _discovery with { WmiAvailable = false, ErrorMessage = "WMI istemcisi kapatıldı." };

            try
            {
                EnsureSession();
                uint? rawCounts = InvokeThermalInfo(AwccOpcodes.InfoOpGetCounts);
                if (!rawCounts.HasValue)
                {
                    _discovery = _discovery with { WmiAvailable = false, ErrorMessage = "Thermal_Information(0x02) geçersiz değer döndü." };
                    return _discovery;
                }

                var (nFans, nSensors, nOther, nModes) = AwccOpcodes.UnpackCounts(rawCounts.Value);
                int total = Math.Clamp(nFans + nSensors + nOther + nModes, 0, 64);

                var fanIds = new List<uint>();
                var sensorIds = new List<uint>();
                var modes = new List<byte>();

                for (uint i = 0; i < total; i++)
                {
                    uint? id = InvokeThermalInfo(AwccOpcodes.InfoOpEnumId, i);
                    if (!id.HasValue) continue;

                    if (i < nFans)
                    {
                        fanIds.Add(id.Value);
                        uint? maxRpm = InvokeThermalInfo(AwccOpcodes.InfoOpFanMaxRpm, id.Value);
                        _maxRpmObserved[id.Value] = maxRpm is >= 2500 and <= 12000 ? (int)maxRpm.Value : 5200;

                        uint? pctProbe = InvokeThermalInfo(AwccOpcodes.InfoOpFanPercent, id.Value);
                        _fanNativePctSupported[id.Value] = pctProbe.HasValue && pctProbe.Value <= 100;
                    }
                    else if (i < nFans + nSensors)
                    {
                        sensorIds.Add(id.Value);
                    }
                    else if (i >= nFans + nSensors + nOther)
                    {
                        modes.Add((byte)(id.Value & 0xFF));
                    }
                }

                // Probe TccControl(0x01) readback cleanly (handles both 0..15 offset and 85..100 ceiling)
                int? tccRead = ProbeTccOffsetNoLock();
                bool tccSupported = tccRead.HasValue;
                if (tccRead.HasValue)
                    _lastAppliedTccOffset = tccRead.Value;

                _discovery = new HardwareDiscovery(
                    WmiAvailable: true,
                    RawCounts: rawCounts.Value,
                    FanIds: fanIds,
                    SensorIds: sensorIds,
                    SupportedModes: modes,
                    NvmlAvailable: false,
                    GpuName: string.Empty,
                    TccSupported: tccSupported,
                    ErrorMessage: null);

                _logger.LogInformation(
                    "AWCC WMI keşfedildi: Counts=0x{Counts:X8}, Fans=[{Fans}], Sensors=[{Sensors}], Modes=[{Modes}], TccRead={Tcc}",
                    rawCounts.Value,
                    string.Join(",", fanIds.Select(f => $"0x{f:X2}")),
                    string.Join(",", sensorIds.Select(s => $"0x{s:X}")),
                    string.Join(",", modes.Select(m => $"0x{m:X2}")),
                    tccRead?.ToString() ?? "Desteksiz");

                return _discovery;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "AWCC WMI başlatma/keşif başarısız (Yönetici/LocalSystem yetkisi gerekir).");
                ResetSession();
                _discovery = _discovery with { WmiAvailable = false, ErrorMessage = ex.Message };
                return _discovery;
            }
        }
    }

    public AwccReadResult ReadTelemetry()
    {
        lock (_lock)
        {
            if (_disposed)
                return new AwccReadResult(false, [], [], null, false, null, null, null, false, "WMI istemcisi kapatıldı.");

            try
            {
                if (!_discovery.WmiAvailable || _awccInstance is null)
                {
                    InitializeAndDiscover();
                    if (!_discovery.WmiAvailable)
                    {
                        return new AwccReadResult(false, [], [], null, false, null, null, null, false, _discovery.ErrorMessage);
                    }
                }

                var fans = new List<FanTelemetry>(_discovery.FanIds.Count);
                for (int i = 0; i < _discovery.FanIds.Count; i++)
                {
                    uint fid = _discovery.FanIds[i];
                    uint? rpmVal = InvokeThermalInfo(AwccOpcodes.InfoOpFanRpm, fid);
                    int rpm = rpmVal is <= 15000 ? (int)rpmVal.Value : 0;

                    int maxObserved = _maxRpmObserved.TryGetValue(fid, out int knownMax) ? knownMax : 5200;
                    if (rpm > maxObserved && rpm <= 12000)
                    {
                        maxObserved = rpm;
                        _maxRpmObserved[fid] = maxObserved;
                    }

                    bool nativePctSupported = _fanNativePctSupported.TryGetValue(fid, out bool sup) && sup;
                    uint? nativePct = nativePctSupported ? InvokeThermalInfo(AwccOpcodes.InfoOpFanPercent, fid) : null;

                    uint? boostVal = InvokeThermalInfo(AwccOpcodes.InfoOpFanBoost, fid);
                    int boost = boostVal is <= 100 ? (int)boostVal.Value : 0;

                    int estPct = ThermalSafetyEngine.EstimateFanPercent(rpm, nativePct, maxObserved, boost);

                    fans.Add(new FanTelemetry(
                        FanId: fid,
                        Name: AwccOpcodes.GetDefaultFanName(fid, i),
                        Rpm: rpm,
                        EstimatedPercent: estPct,
                        Boost: boost,
                        MaxRpmObserved: maxObserved,
                        NativePercentSupported: nativePctSupported));
                }

                var sensors = new List<SensorTelemetry>(_discovery.SensorIds.Count);
                int? cpuTemp = null;
                int? gpuTemp = null;

                for (int i = 0; i < _discovery.SensorIds.Count; i++)
                {
                    uint sid = _discovery.SensorIds[i];
                    uint? tempRaw = InvokeThermalInfo(AwccOpcodes.InfoOpSensorTemp, sid);
                    int? tempC = tempRaw is >= 1 and <= 130 ? (int)tempRaw.Value : null;
                    string name = AwccOpcodes.GetDefaultSensorName(sid, i);

                    sensors.Add(new SensorTelemetry(sid, name, tempC));

                    if (sid is 0x101 or 0x01 || (cpuTemp is null && i == 0))
                        cpuTemp = tempC;
                    else if (sid is 0x106 or 0x06 || (gpuTemp is null && i == 1))
                        gpuTemp = tempC;
                }

                uint? modeRaw = InvokeThermalInfo(AwccOpcodes.InfoOpActiveThermalMode);
                byte? activeMode = modeRaw.HasValue ? (byte)(modeRaw.Value & 0xFF) : null;

                uint? gsRaw = InvokeRawMethod(AwccOpcodes.MethodGameShiftStatus, AwccOpcodes.GameShiftOpQuery);
                bool gameShiftActive = gsRaw.HasValue && gsRaw.Value != 0;

                int? tccOffset = null;
                if (_discovery.TccSupported)
                {
                    tccOffset = ProbeTccOffsetNoLock() ?? _lastAppliedTccOffset;
                }

                return new AwccReadResult(true, fans, sensors, activeMode, gameShiftActive, cpuTemp, gpuTemp, tccOffset, _discovery.TccSupported, null);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "AWCC WMI okuma hatası.");
                ResetSession();
                return new AwccReadResult(false, [], [], null, false, null, null, null, false, ex.Message);
            }
        }
    }

    public bool SetThermalMode(byte modeId)
    {
        lock (_lock)
        {
            if (_disposed) return false;

            try
            {
                EnsureSession();
                uint? res = InvokeRawMethod(AwccOpcodes.MethodThermalControl, AwccOpcodes.PackThermalControlMode(modeId));
                _logger.LogInformation("AWCC Thermal_Control mode=0x{Mode:X2} -> argr={Res}", modeId, res?.ToString() ?? "SENTINEL");
                return res.HasValue;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "AWCC Thermal_Control(0x{Mode:X2}) başarısız.", modeId);
                ResetSession();
                return false;
            }
        }
    }

    public bool SetFanBoost(uint fanId, int boostPercent)
    {
        lock (_lock)
        {
            if (_disposed) return false;

            try
            {
                EnsureSession();
                byte clamped = (byte)Math.Clamp(boostPercent, 0, 100);
                uint? res = InvokeRawMethod(
                    AwccOpcodes.MethodThermalControl,
                    AwccOpcodes.PackThermalControlBoost(fanId, clamped));
                return res.HasValue;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "AWCC fan boost (0x{FanId:X2} -> {Boost}%) ayarlanamadı.", fanId, boostPercent);
                ResetSession();
                return false;
            }
        }
    }

    public bool SetFanBoostPerFan(int cpuBoostPercent, int gpuBoostPercent)
    {
        lock (_lock)
        {
            if (_disposed) return false;

            try
            {
                EnsureSession();
                if (_discovery.FanIds.Count == 0)
                    return false;

                byte clampedCpu = (byte)Math.Clamp(cpuBoostPercent, 0, 100);
                byte clampedGpu = (byte)Math.Clamp(gpuBoostPercent, 0, 100);
                bool allOk = true;

                for (int i = 0; i < _discovery.FanIds.Count; i++)
                {
                    uint fid = _discovery.FanIds[i];
                    byte target = fid switch
                    {
                        0x32 => clampedCpu,
                        0x33 => clampedGpu,
                        _ => i == 0 ? clampedCpu : clampedGpu
                    };

                    uint? res = InvokeRawMethod(
                        AwccOpcodes.MethodThermalControl,
                        AwccOpcodes.PackThermalControlBoost(fid, target));
                    if (!res.HasValue) allOk = false;
                }

                return allOk;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "AWCC fan boost (CPU={Cpu}%, GPU={Gpu}%) ayarlanamadı.", cpuBoostPercent, gpuBoostPercent);
                ResetSession();
                return false;
            }
        }
    }

    public bool SetFanBoostAll(int boostPercent)
        => SetFanBoostPerFan(boostPercent, boostPercent);

    public bool SetGameShift(bool enable)
    {
        lock (_lock)
        {
            if (_disposed) return false;

            try
            {
                EnsureSession();
                uint? current = InvokeRawMethod(AwccOpcodes.MethodGameShiftStatus, AwccOpcodes.GameShiftOpQuery);
                if (!current.HasValue)
                {
                    _logger.LogWarning("AWCC GameShiftStatus sorgusu sentinel/null döndü; kör toggle iptal edildi.");
                    return false;
                }

                bool isOn = current.Value != 0;
                if (isOn == enable)
                    return true;

                uint? toggle = InvokeRawMethod(AwccOpcodes.MethodGameShiftStatus, AwccOpcodes.GameShiftOpToggle);
                if (!toggle.HasValue)
                {
                    _logger.LogWarning("AWCC GameShiftStatus toggle sentinel döndü (hedef={Enable}).", enable);
                    return false;
                }

                uint? verify = InvokeRawMethod(AwccOpcodes.MethodGameShiftStatus, AwccOpcodes.GameShiftOpQuery);
                bool verified = verify.HasValue && (verify.Value != 0) == enable;
                _logger.LogInformation("AWCC GameShiftStatus toggle -> target={Enable}, argr={Res}, verified={Verified}",
                    enable, toggle.Value, verified);
                return verified;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "AWCC GameShiftStatus({Enable}) başarısız.", enable);
                ResetSession();
                return false;
            }
        }
    }

    public bool TrySetTccOffset(int offsetC)
    {
        lock (_lock)
        {
            if (_disposed || !_discovery.WmiAvailable)
                return false;

            try
            {
                EnsureSession();
                byte clamped = (byte)Math.Clamp(offsetC, 0, 15);
                uint? res = InvokeRawMethod(AwccOpcodes.MethodTccControl, AwccOpcodes.PackTccSet(clamped));
                if (!res.HasValue)
                {
                    // BIOS returned sentinel (>= 0xFFFFFFF0) -> gracefully mark unsupported
                    _discovery = _discovery with { TccSupported = false };
                    _logger.LogInformation("AWCC TccControl({Offset}) BIOS tarafından desteklenmiyor (sentinel); güvenli yoksayıldı.", clamped);
                    return false;
                }

                int? readback = ProbeTccOffsetNoLock();
                if (!readback.HasValue)
                {
                    _logger.LogWarning("AWCC TccControl({Offset}) yazıldı (argr={Res}) fakat geri okuma doğrulanamadı; TccSupported değişmedi.",
                        clamped, res.Value);
                    return false;
                }

                _lastAppliedTccOffset = readback.Value;
                _discovery = _discovery with { TccSupported = true };

                _logger.LogInformation("AWCC TccControl uygulandı: istenen=-{Req}°C, aktif=-{Act}°C ({Ceil}°C tavan)",
                    clamped, _lastAppliedTccOffset.Value, AwccOpcodes.ComputeTccCeilingC(_lastAppliedTccOffset.Value));
                return true;
            }
            catch (CimException ex)
            {
                if (ex.NativeErrorCode is NativeErrorCode.MethodNotFound or NativeErrorCode.NotSupported)
                {
                    _discovery = _discovery with { TccSupported = false };
                }
                else
                {
                    ResetSession();
                }

                _logger.LogWarning(ex, "AWCC TccControl({Offset}) WMI hatası ({Code}); güvenli yoksayıldı.", offsetC, ex.NativeErrorCode);
                return false;
            }
            catch (Exception ex)
            {
                ResetSession();
                _logger.LogWarning(ex, "AWCC TccControl({Offset}) hata verdi; güvenli yoksayıldı.", offsetC);
                return false;
            }
        }
    }

    public void RestoreBiosAutoFailSafe()
    {
        lock (_lock)
        {
            if (_disposed) return;

            try
            {
                EnsureSession();
                uint? gs = InvokeRawMethod(AwccOpcodes.MethodGameShiftStatus, AwccOpcodes.GameShiftOpQuery);
                if (gs.HasValue && gs.Value != 0)
                    InvokeRawMethod(AwccOpcodes.MethodGameShiftStatus, AwccOpcodes.GameShiftOpToggle);

                InvokeRawMethod(AwccOpcodes.MethodThermalControl, AwccOpcodes.PackThermalControlMode(AwccOpcodes.ModeBalanced));
                _logger.LogWarning("AWCC Fail-Safe uygulandı: GameShift KAPALI + Thermal_Control(0xA0 BIOS Auto).");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "AWCC Fail-Safe çağrısı başarısız.");
                ResetSession();
            }
        }
    }

    private int? ProbeTccOffsetNoLock()
    {
        try
        {
            uint? raw = InvokeRawMethod(AwccOpcodes.MethodTccControl, AwccOpcodes.TccOpGet);
            return AwccOpcodes.NormalizeTccOffset(raw);
        }
        catch
        {
            return null;
        }
    }

    private void EnsureSession()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_session is not null && _awccInstance is not null)
            return;

        ResetSession();
        _session = CimSession.Create(null);
        _awccInstance = _session.EnumerateInstances(AwccOpcodes.WmiNamespace, AwccOpcodes.WmiClassName).FirstOrDefault()
                        ?? throw new InvalidOperationException("root\\WMI:AWCCWmiMethodFunction örneği bulunamadı.");
    }

    private uint? InvokeThermalInfo(byte op, uint id = 0)
        => InvokeRawMethod(AwccOpcodes.MethodThermalInformation, AwccOpcodes.PackThermalInfo(op, id));

    private uint? InvokeRawMethod(string methodName, uint arg2)
    {
        if (_session is null || _awccInstance is null)
            throw new InvalidOperationException("WMI oturumu hazır değil.");

        using var parameters = new CimMethodParametersCollection
        {
            CimMethodParameter.Create("arg2", arg2, CimType.UInt32, CimFlags.In)
        };

        using CimMethodResult result = _session.InvokeMethod(
            AwccOpcodes.WmiNamespace,
            _awccInstance,
            methodName,
            parameters);

        object? rawOut = result.OutParameters["argr"]?.Value;
        if (rawOut is null)
            return null;

        uint val = Convert.ToUInt32(rawOut);
        return AwccOpcodes.Sanitize(val);
    }

    private void ResetSession()
    {
        _awccInstance?.Dispose();
        _awccInstance = null;
        _session?.Dispose();
        _session = null;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            ResetSession();
            _disposed = true;
        }
    }
}
