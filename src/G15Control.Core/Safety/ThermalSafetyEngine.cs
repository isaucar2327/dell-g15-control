using System.Diagnostics;
using G15Control.Core.Constants;
using G15Control.Core.Models;

namespace G15Control.Core.Safety;

public sealed record ThermalSafetyInput(
    DateTimeOffset NowUtc,
    ProfileId ActiveProfile,
    int? CpuTempC,
    int? GpuTempC,
    bool WmiReadOk,
    bool NvmlReadOk,
    IReadOnlyList<FanCurvePoint>? CustomFanCurve,
    bool CustomManualFanMode,
    TimeSpan? MonotonicNow = null,
    CustomFanMode CustomFanMode = CustomFanMode.Curve,
    int FixedCpuFanPercent = 60,
    int FixedGpuFanPercent = 60,
    bool SyncFixedFans = true);

public sealed record ThermalSafetyDecision(
    bool FailSafeBiosAuto,
    bool EmergencyOverrideActive,
    bool FloorLockActive,
    int? TargetCustomFanPercent,
    int? MandatoryFloorPercent,
    byte? OverrideBiosMode,
    bool ForceGameShiftOn,
    bool ForceGameShiftOff,
    bool ReleaseGpuClockLock,
    string Reason,
    int? TargetCustomCpuFanPercent = null,
    int? TargetCustomGpuFanPercent = null);

/// <summary>
/// Hardcoded, non-bypassable thermal protection state machine.
/// Enforces:
/// 1) Custom floor fan lock (Curve &amp; FixedPercent): max(CPU, GPU) &gt;= 75 C -&gt; min 60%, &gt;= 85 C -&gt; min 85%.
/// 2) Emergency 100% cooling: CPU &gt;= 93 C or GPU &gt;= 84 C continuously for 3s (monotonic) -&gt; G-Mode (0xAB);
///    hysteresis release ONLY when BOTH CPU &lt;= 82 C AND GPU &lt;= 74 C with valid non-null readings.
/// 3) Sensor timeout fail-safe: WMI or GPU sensor outage &gt;= 5s (monotonic) -&gt; BIOS Auto (0xA0) + GameShift off + GPU clock unlock.
///    During 0..5s transient sensor dropout, preserves last known safe temperatures and fan floors.
/// </summary>
public sealed class ThermalSafetyEngine
{
    public const int FloorTier1TempC = 75;
    public const int FloorTier1MinPercent = 60;
    public const int FloorTier2TempC = 85;
    public const int FloorTier2MinPercent = 85;

    public const int EmergencyCpuTempC = 93;
    public const int EmergencyGpuTempC = 84;
    public const int EmergencyReleaseCpuTempC = 82;
    public const int EmergencyReleaseGpuTempC = 74;

    public static readonly TimeSpan EmergencyHoldDuration = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan SensorTimeoutDuration = TimeSpan.FromSeconds(5);

    private readonly Func<TimeSpan>? _monotonicClock;

    private TimeSpan? _lastMonotonicNow;
    private TimeSpan? _emergencyBreachStartMono;
    private bool _emergencyActive;
    private TimeSpan? _wmiFailureStartMono;
    private TimeSpan? _gpuFailureStartMono;
    private bool _failSafeActive;

    private int? _lastValidCpuTempC;
    private int? _lastValidGpuTempC;
    private int? _lastCustomCpuTargetPercent;
    private int? _lastCustomGpuTargetPercent;

    public ThermalSafetyEngine(Func<TimeSpan>? monotonicClock = null)
    {
        _monotonicClock = monotonicClock;
    }

    public static Func<TimeSpan> CreateStopwatchClock()
    {
        long start = Stopwatch.GetTimestamp();
        return () => Stopwatch.GetElapsedTime(start);
    }

    public bool IsEmergencyActive => _emergencyActive;
    public bool IsFailSafeActive => _failSafeActive;

    public void Reset()
    {
        _lastMonotonicNow = null;
        _emergencyBreachStartMono = null;
        _emergencyActive = false;
        _wmiFailureStartMono = null;
        _gpuFailureStartMono = null;
        _failSafeActive = false;
        _lastValidCpuTempC = null;
        _lastValidGpuTempC = null;
        _lastCustomCpuTargetPercent = null;
        _lastCustomGpuTargetPercent = null;
    }

    public static uint? SanitizeWmiValue(uint raw) => AwccOpcodes.Sanitize(raw);

    public static int EstimateFanPercent(int rpm, uint? nativePercent, int maxRpmObserved, int boost)
    {
        if (nativePercent.HasValue && nativePercent.Value <= 100)
            return (int)nativePercent.Value;

        if (rpm <= 0 && boost <= 0)
            return 0;

        int denom = Math.Max(maxRpmObserved, 4800);
        int fromRpm = (int)Math.Round(Math.Clamp((double)rpm / denom * 100.0, 0.0, 100.0));
        int clampedBoost = Math.Clamp(boost, 0, 100);
        return Math.Clamp(Math.Max(fromRpm, clampedBoost), 0, 100);
    }

    public static int GetMandatoryFloorPercent(int maxTempC)
    {
        if (maxTempC >= FloorTier2TempC) return FloorTier2MinPercent;
        if (maxTempC >= FloorTier1TempC) return FloorTier1MinPercent;
        return 0;
    }

    public static int EvaluateCurve(IReadOnlyList<FanCurvePoint>? curve, int tempC)
    {
        var points = (curve is { Count: > 0 } ? curve : CustomProfileSettings.DefaultCurve())
            .OrderBy(p => p.TempC)
            .ToList();

        if (tempC <= points[0].TempC)
            return Math.Clamp(points[0].BoostPercent, 0, 100);

        if (tempC >= points[^1].TempC)
            return Math.Clamp(points[^1].BoostPercent, 0, 100);

        for (int i = 0; i < points.Count - 1; i++)
        {
            var a = points[i];
            var b = points[i + 1];
            if (tempC >= a.TempC && tempC <= b.TempC)
            {
                if (b.TempC == a.TempC)
                    return Math.Clamp(b.BoostPercent, 0, 100);

                double t = (double)(tempC - a.TempC) / (b.TempC - a.TempC);
                double pct = a.BoostPercent + t * (b.BoostPercent - a.BoostPercent);
                return Math.Clamp((int)Math.Round(pct), 0, 100);
            }
        }

        return Math.Clamp(points[^1].BoostPercent, 0, 100);
    }

    public ThermalSafetyDecision Evaluate(ThermalSafetyInput input)
    {
        TimeSpan nowMono = ResolveMonotonicNow(input);

        // 1. Track sensor availability for 5-second monotonic fail-safe timeout
        bool wmiValid = input.WmiReadOk && input.CpuTempC.HasValue;
        bool gpuValid = input.NvmlReadOk && input.GpuTempC.HasValue;

        if (wmiValid)
        {
            _wmiFailureStartMono = null;
            _lastValidCpuTempC = input.CpuTempC!.Value;
        }
        else
        {
            _wmiFailureStartMono ??= nowMono;
        }

        if (gpuValid)
        {
            _gpuFailureStartMono = null;
            _lastValidGpuTempC = input.GpuTempC!.Value;
        }
        else
        {
            _gpuFailureStartMono ??= nowMono;
        }

        bool wmiTimedOut = _wmiFailureStartMono.HasValue && (nowMono - _wmiFailureStartMono.Value) >= SensorTimeoutDuration;
        bool gpuTimedOut = _gpuFailureStartMono.HasValue && (nowMono - _gpuFailureStartMono.Value) >= SensorTimeoutDuration;

        if (wmiTimedOut || gpuTimedOut)
        {
            _failSafeActive = true;
            _emergencyActive = false;
            _emergencyBreachStartMono = null;
            _lastCustomCpuTargetPercent = null;
            _lastCustomGpuTargetPercent = null;

            string missing = (wmiTimedOut, gpuTimedOut) switch
            {
                (true, true) => "WMI + GPU/NVML",
                (true, false) => "WMI",
                _ => "GPU/NVML"
            };

            return new ThermalSafetyDecision(
                FailSafeBiosAuto: true,
                EmergencyOverrideActive: false,
                FloorLockActive: false,
                TargetCustomFanPercent: null,
                MandatoryFloorPercent: null,
                OverrideBiosMode: AwccOpcodes.ModeBalanced,
                ForceGameShiftOn: false,
                ForceGameShiftOff: true,
                ReleaseGpuClockLock: true,
                Reason: $"FAIL-SAFE: {missing} sensör okuması >=5 sn kesildi -> BIOS Auto (0xA0)");
        }

        _failSafeActive = false;

        // Preserve last known safe temperatures during transient 0..5s dropout so floors never collapse to 0%
        int effectiveCpuTemp = input.CpuTempC ?? _lastValidCpuTempC ?? 0;
        int effectiveGpuTemp = input.GpuTempC ?? _lastValidGpuTempC ?? 0;
        int maxTemp = Math.Max(effectiveCpuTemp, effectiveGpuTemp);

        // 2. Emergency 100% cooling with 3-second monotonic hold and strict non-null hysteresis release
        bool emergencyBreach = (input.CpuTempC.HasValue && input.CpuTempC.Value >= EmergencyCpuTempC)
                               || (input.GpuTempC.HasValue && input.GpuTempC.Value >= EmergencyGpuTempC);

        if (_emergencyActive)
        {
            // Missing/null reading is ALWAYS treated as unsafe while emergency cooling is latched
            bool cpuSafe = input.CpuTempC.HasValue && input.CpuTempC.Value <= EmergencyReleaseCpuTempC;
            bool gpuSafe = input.GpuTempC.HasValue && input.GpuTempC.Value <= EmergencyReleaseGpuTempC;

            if (cpuSafe && gpuSafe)
            {
                _emergencyActive = false;
                _emergencyBreachStartMono = null;
            }
        }
        else if (emergencyBreach)
        {
            _emergencyBreachStartMono ??= nowMono;
            if ((nowMono - _emergencyBreachStartMono.Value) >= EmergencyHoldDuration)
            {
                _emergencyActive = true;
            }
        }
        else if (wmiValid && gpuValid)
        {
            // Only clear breach timer when both sensors report valid non-breach readings
            _emergencyBreachStartMono = null;
        }

        if (_emergencyActive)
        {
            return new ThermalSafetyDecision(
                FailSafeBiosAuto: false,
                EmergencyOverrideActive: true,
                FloorLockActive: true,
                TargetCustomFanPercent: 100,
                MandatoryFloorPercent: 100,
                OverrideBiosMode: AwccOpcodes.ModeGMode,
                ForceGameShiftOn: true,
                ForceGameShiftOff: false,
                ReleaseGpuClockLock: false,
                Reason: $"ACİL SOĞUTMA (%100 / G-Mode): CPU={effectiveCpuTemp}°C GPU={effectiveGpuTemp}°C (bırakma <=82/74°C)",
                TargetCustomCpuFanPercent: 100,
                TargetCustomGpuFanPercent: 100);
        }

        // 3. Mandatory Floor Fan Lock for Custom manual mode (both Curve and FixedPercent)
        if (input.ActiveProfile == ProfileId.Custom && input.CustomManualFanMode)
        {
            int floorPct = GetMandatoryFloorPercent(maxTemp);
            bool anySensorMissing = !wmiValid || !gpuValid;

            int reqCpu;
            int reqGpu;
            string modeLabel;

            if (input.CustomFanMode == CustomFanMode.FixedPercent)
            {
                reqCpu = Math.Clamp(input.FixedCpuFanPercent, 0, 100);
                reqGpu = input.SyncFixedFans ? reqCpu : Math.Clamp(input.FixedGpuFanPercent, 0, 100);
                modeLabel = "Sabit Fan";
            }
            else
            {
                int curvePct = EvaluateCurve(input.CustomFanCurve, maxTemp);
                reqCpu = curvePct;
                reqGpu = curvePct;
                modeLabel = "Özel Eğri";
            }

            int targetCpu = Math.Max(reqCpu, floorPct);
            int targetGpu = Math.Max(reqGpu, floorPct);

            if (anySensorMissing)
            {
                if (_lastCustomCpuTargetPercent.HasValue)
                    targetCpu = Math.Max(targetCpu, _lastCustomCpuTargetPercent.Value);
                if (_lastCustomGpuTargetPercent.HasValue)
                    targetGpu = Math.Max(targetGpu, _lastCustomGpuTargetPercent.Value);
            }

            _lastCustomCpuTargetPercent = targetCpu;
            _lastCustomGpuTargetPercent = targetGpu;

            bool floorApplied = floorPct > 0 && (reqCpu < floorPct || reqGpu < floorPct);
            int combinedTarget = Math.Max(targetCpu, targetGpu);

            string reason;
            if (floorApplied)
            {
                reason = $"Taban Kilidi Aktif ({maxTemp}°C -> min %{floorPct}, CPU %{targetCpu} / GPU %{targetGpu})";
            }
            else if (input.CustomFanMode == CustomFanMode.FixedPercent)
            {
                reason = floorPct > 0
                    ? $"{modeLabel} CPU %{targetCpu} / GPU %{targetGpu} (taban %{floorPct} karşılandı)"
                    : $"{modeLabel} CPU %{targetCpu} / GPU %{targetGpu}";
            }
            else
            {
                reason = floorPct > 0
                    ? $"{modeLabel} %{combinedTarget} (taban %{floorPct} karşılandı)"
                    : $"{modeLabel} %{combinedTarget}";
            }

            return new ThermalSafetyDecision(
                FailSafeBiosAuto: false,
                EmergencyOverrideActive: false,
                FloorLockActive: floorApplied,
                TargetCustomFanPercent: combinedTarget,
                MandatoryFloorPercent: floorPct > 0 ? floorPct : null,
                OverrideBiosMode: null,
                ForceGameShiftOn: false,
                ForceGameShiftOff: false,
                ReleaseGpuClockLock: false,
                Reason: reason,
                TargetCustomCpuFanPercent: targetCpu,
                TargetCustomGpuFanPercent: targetGpu);
        }

        _lastCustomCpuTargetPercent = null;
        _lastCustomGpuTargetPercent = null;

        return new ThermalSafetyDecision(
            FailSafeBiosAuto: false,
            EmergencyOverrideActive: false,
            FloorLockActive: false,
            TargetCustomFanPercent: null,
            MandatoryFloorPercent: null,
            OverrideBiosMode: null,
            ForceGameShiftOn: false,
            ForceGameShiftOff: false,
            ReleaseGpuClockLock: false,
            Reason: "Normal (Güvenlik İzlemede)");
    }

    private TimeSpan ResolveMonotonicNow(ThermalSafetyInput input)
    {
        TimeSpan raw = input.MonotonicNow
                       ?? (_monotonicClock is not null ? _monotonicClock() : (input.NowUtc - DateTimeOffset.UnixEpoch));

        // Never allow time to move backwards even if a caller passes a regressing wall-clock timestamp
        if (_lastMonotonicNow.HasValue && raw < _lastMonotonicNow.Value)
            return _lastMonotonicNow.Value;

        _lastMonotonicNow = raw;
        return raw;
    }
}
