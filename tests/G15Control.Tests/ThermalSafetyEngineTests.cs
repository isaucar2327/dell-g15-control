using G15Control.Core.Constants;
using G15Control.Core.Models;
using G15Control.Core.Safety;
using Xunit;

namespace G15Control.Tests;

public sealed class ThermalSafetyEngineTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 7, 20, 0, 0, TimeSpan.Zero);

    private static List<FanCurvePoint> LowDangerousCurve() =>
    [
        new(40, 10),
        new(60, 15),
        new(75, 20),
        new(85, 25),
        new(95, 30)
    ];

    [Fact]
    public void SanitizeWmiValue_Filters0xFFFFFFFE_NeverExposes4294967294()
    {
        Assert.Null(ThermalSafetyEngine.SanitizeWmiValue(0xFFFFFFFEu));
        Assert.Null(ThermalSafetyEngine.SanitizeWmiValue(0xFFFFFFFFu));
        Assert.Equal(1960u, ThermalSafetyEngine.SanitizeWmiValue(1960u));
    }

    [Fact]
    public void EstimateFanPercent_FallsBackToRpmAndBoostWhenNativePercentUnsupported()
    {
        uint? val06 = ThermalSafetyEngine.SanitizeWmiValue(0xFFFFFFFEu);
        int pct = ThermalSafetyEngine.EstimateFanPercent(rpm: 2600, nativePercent: val06, maxRpmObserved: 5200, boost: 0);

        Assert.Null(val06);
        Assert.Equal(50, pct);
    }

    [Fact]
    public void CustomFloorLock_Below75C_FollowsUserCurve()
    {
        var engine = new ThermalSafetyEngine();
        var decision = engine.Evaluate(new ThermalSafetyInput(
            T0, ProfileId.Custom, CpuTempC: 74, GpuTempC: 68, WmiReadOk: true, NvmlReadOk: true,
            CustomFanCurve: LowDangerousCurve(), CustomManualFanMode: true));

        Assert.False(decision.FloorLockActive);
        Assert.False(decision.EmergencyOverrideActive);
        Assert.Null(decision.MandatoryFloorPercent);
        Assert.InRange(decision.TargetCustomFanPercent!.Value, 15, 25);
    }

    [Theory]
    [InlineData(75, 60, 60)]
    [InlineData(80, 70, 60)]
    [InlineData(84, 70, 60)]
    [InlineData(85, 70, 85)]
    [InlineData(90, 72, 85)]
    [InlineData(65, 78, 60)]
    public void CustomFloorLock_EnforcesMandatory60And85Floors(int cpuC, int gpuC, int expectedFloor)
    {
        var engine = new ThermalSafetyEngine();
        var decision = engine.Evaluate(new ThermalSafetyInput(
            T0, ProfileId.Custom, cpuC, gpuC, WmiReadOk: true, NvmlReadOk: true,
            CustomFanCurve: LowDangerousCurve(), CustomManualFanMode: true));

        Assert.True(decision.FloorLockActive);
        Assert.Equal(expectedFloor, decision.MandatoryFloorPercent);
        Assert.Equal(expectedFloor, decision.TargetCustomFanPercent);
    }

    [Fact]
    public void CustomFloorLock_AllowsUserCurveHigherThanFloor()
    {
        var engine = new ThermalSafetyEngine();
        var aggressiveCurve = new List<FanCurvePoint> { new(40, 50), new(80, 92), new(90, 100) };

        var decision = engine.Evaluate(new ThermalSafetyInput(
            T0, ProfileId.Custom, CpuTempC: 80, GpuTempC: 65, WmiReadOk: true, NvmlReadOk: true,
            CustomFanCurve: aggressiveCurve, CustomManualFanMode: true));

        Assert.False(decision.FloorLockActive);
        Assert.Equal(60, decision.MandatoryFloorPercent);
        Assert.Equal(92, decision.TargetCustomFanPercent);
    }

    [Fact]
    public void EmergencyOverride_Requires3SecondsContinuousBreach_ThenHysteresisRelease()
    {
        var engine = new ThermalSafetyEngine();

        // t=0s: CPU 93C -> starts timer, not yet active
        var d0 = engine.Evaluate(new ThermalSafetyInput(T0, ProfileId.Balanced, 93, 70, true, true, null, false));
        Assert.False(d0.EmergencyOverrideActive);

        // t=2.9s: still below 3s hold
        var d1 = engine.Evaluate(new ThermalSafetyInput(T0.AddMilliseconds(2900), ProfileId.Balanced, 94, 71, true, true, null, false));
        Assert.False(d1.EmergencyOverrideActive);

        // t=3.0s: triggers Emergency G-Mode (0xAB) + 100%
        var d2 = engine.Evaluate(new ThermalSafetyInput(T0.AddSeconds(3), ProfileId.Balanced, 93, 71, true, true, null, false));
        Assert.True(d2.EmergencyOverrideActive);
        Assert.Equal(AwccOpcodes.ModeGMode, d2.OverrideBiosMode);
        Assert.True(d2.ForceGameShiftOn);
        Assert.Equal(100, d2.TargetCustomFanPercent);

        // t=6s: CPU drops to 83C (still > 82C release threshold) -> MUST stay latched
        var d3 = engine.Evaluate(new ThermalSafetyInput(T0.AddSeconds(6), ProfileId.Balanced, 83, 70, true, true, null, false));
        Assert.True(d3.EmergencyOverrideActive);

        // t=8s: CPU <= 82C but GPU 75C (> 74C release threshold) -> MUST stay latched
        var d4 = engine.Evaluate(new ThermalSafetyInput(T0.AddSeconds(8), ProfileId.Balanced, 80, 75, true, true, null, false));
        Assert.True(d4.EmergencyOverrideActive);

        // t=10s: CPU <= 82C AND GPU <= 74C -> releases emergency override
        var d5 = engine.Evaluate(new ThermalSafetyInput(T0.AddSeconds(10), ProfileId.Balanced, 82, 74, true, true, null, false));
        Assert.False(d5.EmergencyOverrideActive);
        Assert.Null(d5.OverrideBiosMode);
    }

    [Fact]
    public void EmergencyOverride_TriggersOnGpu84CFor3Seconds_AndResetsTimerOnDip()
    {
        var engine = new ThermalSafetyEngine();

        engine.Evaluate(new ThermalSafetyInput(T0, ProfileId.Performance, 75, 84, true, true, null, false));
        engine.Evaluate(new ThermalSafetyInput(T0.AddSeconds(2), ProfileId.Performance, 75, 85, true, true, null, false));

        // Dip to 83C at t=2.5s resets hold timer
        var dip = engine.Evaluate(new ThermalSafetyInput(T0.AddMilliseconds(2500), ProfileId.Performance, 75, 83, true, true, null, false));
        Assert.False(dip.EmergencyOverrideActive);

        // New breach at t=3s -> still not triggered at t=5s (only 2s elapsed)
        engine.Evaluate(new ThermalSafetyInput(T0.AddSeconds(3), ProfileId.Performance, 75, 84, true, true, null, false));
        var d2s = engine.Evaluate(new ThermalSafetyInput(T0.AddSeconds(5), ProfileId.Performance, 75, 84, true, true, null, false));
        Assert.False(d2s.EmergencyOverrideActive);

        // At t=6s (3s continuous) -> triggers
        var d3s = engine.Evaluate(new ThermalSafetyInput(T0.AddSeconds(6), ProfileId.Performance, 75, 84, true, true, null, false));
        Assert.True(d3s.EmergencyOverrideActive);
        Assert.Equal(AwccOpcodes.ModeGMode, d3s.OverrideBiosMode);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void SensorTimeoutFailSafe_TriggersBiosAutoAfter5SecondsOutage(bool wmiOk, bool nvmlOk)
    {
        var engine = new ThermalSafetyEngine();

        var d0 = engine.Evaluate(new ThermalSafetyInput(T0, ProfileId.Custom, wmiOk ? 60 : null, nvmlOk ? 55 : null, wmiOk, nvmlOk, LowDangerousCurve(), true));
        Assert.False(d0.FailSafeBiosAuto);

        var d4 = engine.Evaluate(new ThermalSafetyInput(T0.AddMilliseconds(4900), ProfileId.Custom, wmiOk ? 60 : null, nvmlOk ? 55 : null, wmiOk, nvmlOk, LowDangerousCurve(), true));
        Assert.False(d4.FailSafeBiosAuto);

        var d5 = engine.Evaluate(new ThermalSafetyInput(T0.AddSeconds(5), ProfileId.Custom, wmiOk ? 60 : null, nvmlOk ? 55 : null, wmiOk, nvmlOk, LowDangerousCurve(), true));
        Assert.True(d5.FailSafeBiosAuto);
        Assert.Equal(AwccOpcodes.ModeBalanced, d5.OverrideBiosMode);
        Assert.True(d5.ForceGameShiftOff);
        Assert.True(d5.ReleaseGpuClockLock);

        // Recovers cleanly when sensors return
        var recovered = engine.Evaluate(new ThermalSafetyInput(T0.AddSeconds(6), ProfileId.Balanced, 55, 50, true, true, null, false));
        Assert.False(recovered.FailSafeBiosAuto);
    }

    [Fact]
    public void EmergencyOverride_DoesNotReleaseOnSingleNullSensorReading()
    {
        var engine = new ThermalSafetyEngine();

        // Trigger emergency via CPU >= 93C for 3s
        engine.Evaluate(new ThermalSafetyInput(T0, ProfileId.Balanced, 95, 65, true, true, null, false));
        var active = engine.Evaluate(new ThermalSafetyInput(T0.AddSeconds(3), ProfileId.Balanced, 95, 65, true, true, null, false));
        Assert.True(active.EmergencyOverrideActive);

        // Single transient WMI null read (GPU still 65C <= 74C) MUST NOT release emergency cooling
        var cpuNull = engine.Evaluate(new ThermalSafetyInput(T0.AddSeconds(4), ProfileId.Balanced, null, 65, false, true, null, false));
        Assert.True(cpuNull.EmergencyOverrideActive);

        // Single transient NVML null read (CPU 80C <= 82C) MUST NOT release emergency cooling
        var gpuNull = engine.Evaluate(new ThermalSafetyInput(T0.AddSeconds(5), ProfileId.Balanced, 80, null, true, false, null, false));
        Assert.True(gpuNull.EmergencyOverrideActive);

        // Only releases when BOTH sensors return valid cool temperatures
        var released = engine.Evaluate(new ThermalSafetyInput(T0.AddSeconds(6), ProfileId.Balanced, 80, 70, true, true, null, false));
        Assert.False(released.EmergencyOverrideActive);
    }

    [Fact]
    public void CustomFloorLock_PreservesFloorDuringTransient1To4SecondNullSensorDropout()
    {
        var engine = new ThermalSafetyEngine();

        // CPU 88C -> mandatory 85% floor
        var initial = engine.Evaluate(new ThermalSafetyInput(
            T0, ProfileId.Custom, CpuTempC: 88, GpuTempC: 55, WmiReadOk: true, NvmlReadOk: true,
            CustomFanCurve: LowDangerousCurve(), CustomManualFanMode: true));
        Assert.Equal(85, initial.TargetCustomFanPercent);

        // Transient WMI dropout for 1s..4s: floor MUST stay 85%, never drop to 0%/20%
        for (int sec = 1; sec <= 4; sec++)
        {
            var duringDropout = engine.Evaluate(new ThermalSafetyInput(
                T0.AddSeconds(sec), ProfileId.Custom, CpuTempC: null, GpuTempC: 55, WmiReadOk: false, NvmlReadOk: true,
                CustomFanCurve: LowDangerousCurve(), CustomManualFanMode: true));

            Assert.False(duringDropout.FailSafeBiosAuto);
            Assert.Equal(85, duringDropout.MandatoryFloorPercent);
            Assert.Equal(85, duringDropout.TargetCustomCpuFanPercent);
            Assert.Equal(85, duringDropout.TargetCustomGpuFanPercent);
        }
    }

    [Fact]
    public void CustomFixedPercentMode_AppliesSplitTargetsAndEnforcesMandatoryFloors()
    {
        var engine = new ThermalSafetyEngine();

        // Below 75C: honors separate CPU/GPU fixed targets
        var cool = engine.Evaluate(new ThermalSafetyInput(
            T0, ProfileId.Custom, CpuTempC: 60, GpuTempC: 55, WmiReadOk: true, NvmlReadOk: true,
            CustomFanCurve: null, CustomManualFanMode: true,
            CustomFanMode: CustomFanMode.FixedPercent, FixedCpuFanPercent: 30, FixedGpuFanPercent: 45, SyncFixedFans: false));
        Assert.False(cool.FloorLockActive);
        Assert.Equal(30, cool.TargetCustomCpuFanPercent);
        Assert.Equal(45, cool.TargetCustomGpuFanPercent);

        // At 76C: mandatory 60% floor overrides lower fixed settings
        var warm = engine.Evaluate(new ThermalSafetyInput(
            T0.AddSeconds(1), ProfileId.Custom, CpuTempC: 76, GpuTempC: 55, WmiReadOk: true, NvmlReadOk: true,
            CustomFanCurve: null, CustomManualFanMode: true,
            CustomFanMode: CustomFanMode.FixedPercent, FixedCpuFanPercent: 30, FixedGpuFanPercent: 70, SyncFixedFans: false));
        Assert.True(warm.FloorLockActive);
        Assert.Equal(60, warm.TargetCustomCpuFanPercent);
        Assert.Equal(70, warm.TargetCustomGpuFanPercent);

        // At 86C: mandatory 85% floor overrides both
        var hot = engine.Evaluate(new ThermalSafetyInput(
            T0.AddSeconds(2), ProfileId.Custom, CpuTempC: 86, GpuTempC: 60, WmiReadOk: true, NvmlReadOk: true,
            CustomFanCurve: null, CustomManualFanMode: true,
            CustomFanMode: CustomFanMode.FixedPercent, FixedCpuFanPercent: 30, FixedGpuFanPercent: 70, SyncFixedFans: false));
        Assert.True(hot.FloorLockActive);
        Assert.Equal(85, hot.TargetCustomCpuFanPercent);
        Assert.Equal(85, hot.TargetCustomGpuFanPercent);
    }

    [Fact]
    public void MonotonicClock_IgnoresBackwardWallClockJumps()
    {
        TimeSpan mono = TimeSpan.Zero;
        var engine = new ThermalSafetyEngine(() => mono);

        engine.Evaluate(new ThermalSafetyInput(T0, ProfileId.Balanced, 95, 70, true, true, null, false));
        mono = TimeSpan.FromSeconds(3);

        // Wall-clock jumped backward by 1 hour, but monotonic clock advanced 3s -> MUST still trigger emergency
        var d = engine.Evaluate(new ThermalSafetyInput(T0.AddHours(-1), ProfileId.Balanced, 95, 70, true, true, null, false));
        Assert.True(d.EmergencyOverrideActive);
    }
}
