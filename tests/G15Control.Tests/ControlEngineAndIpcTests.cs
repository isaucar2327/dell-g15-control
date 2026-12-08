using System.Text;
using G15Control.Core.Constants;
using G15Control.Core.Ipc;
using G15Control.Core.Models;
using G15Control.Service.Hardware;
using G15Control.Service.Ipc;
using G15Control.Service.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace G15Control.Tests;

public sealed class ControlEngineAndIpcTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _settingsPath;

    public ControlEngineAndIpcTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "G15ControlTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _settingsPath = Path.Combine(_tempDir, "settings.json");
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task BoundedLineReader_ReadsValidLinesAndRejectsOversizedStreamWithoutOom()
    {
        // Valid multi-line stream with CRLF and LF
        byte[] validBytes = Encoding.UTF8.GetBytes("{\"command\":\"Ping\"}\r\n{\"command\":\"GetTelemetry\"}\n");
        await using (var ms = new MemoryStream(validBytes))
        {
            var reader = new BoundedLineReader(ms, IpcProtocol.MaxMessageBytes);
            var (line1, tooLarge1) = await reader.ReadLineAsync(CancellationToken.None);
            var (line2, tooLarge2) = await reader.ReadLineAsync(CancellationToken.None);
            var (line3, tooLarge3) = await reader.ReadLineAsync(CancellationToken.None);

            Assert.False(tooLarge1);
            Assert.Equal("{\"command\":\"Ping\"}", line1);
            Assert.False(tooLarge2);
            Assert.Equal("{\"command\":\"GetTelemetry\"}", line2);
            Assert.False(tooLarge3);
            Assert.Null(line3);
        }

        // Oversized newline-less stream must trip TooLarge immediately at cap without reading full stream
        byte[] hugeNoNewline = new byte[64 * 1024];
        Array.Fill(hugeNoNewline, (byte)'A');
        await using (var ms = new MemoryStream(hugeNoNewline))
        {
            var reader = new BoundedLineReader(ms, maxBytes: 1024);
            var (line, tooLarge) = await reader.ReadLineAsync(CancellationToken.None);
            Assert.True(tooLarge);
            Assert.Null(line);
            Assert.True(ms.Position <= 8192);
        }
    }

    [Fact]
    public void ControlEngine_OptimusD3Cold_WithWmiGpuFallback_DoesNotTriggerFalseFailSafe()
    {
        TimeSpan now = TimeSpan.Zero;
        var wmi = new FakeAwccWmiClient { CpuTempC = 55, GpuTempC = 46, ActiveMode = AwccOpcodes.ModeBalanced };
        var nvml = new FakeNvmlClient { Available = false, DeviceAsleep = true, TempC = null };

        using var engine = CreateEngine(wmi, nvml, new FakePowerPlanController(), new FakePdhMonitor(), new FakeDellServiceController(), () => now);
        engine.Initialize();

        for (int s = 1; s <= 10; s++)
        {
            now = TimeSpan.FromSeconds(s);
            engine.TickSafetyAndTelemetry();
        }

        var snap = engine.GetLatestTelemetry();
        Assert.False(snap.Safety.FailSafeBiosAutoActive);
        Assert.Equal(0, wmi.FailSafeCount);
    }

    [Fact]
    public void ControlEngine_GKeyToggle_SwitchesToUltraAndReturnsToPreviousProfile()
    {
        TimeSpan now = TimeSpan.Zero;
        var wmi = new FakeAwccWmiClient { CpuTempC = 55, GpuTempC = 48 };
        var nvml = new FakeNvmlClient { Available = true, TempC = 48 };

        using var engine = CreateEngine(wmi, nvml, new FakePowerPlanController(), new FakePdhMonitor(), new FakeDellServiceController(), () => now);
        engine.Initialize();

        var (okPerf, _) = engine.ApplyProfile(ProfileId.Performance, persist: true);
        Assert.True(okPerf);
        Assert.Equal(ProfileId.Performance, engine.GetSettings().ActiveProfile);

        // Press G-Key -> UltraGMode (saves Performance as LastNonGModeProfile)
        var (okOn, _) = engine.ToggleGMode();
        Assert.True(okOn);
        Assert.Equal(ProfileId.UltraGMode, engine.GetSettings().ActiveProfile);
        Assert.Equal(ProfileId.Performance, engine.GetSettings().LastNonGModeProfile);
        Assert.True(wmi.GameShiftActive);

        // Press G-Key again -> returns to Performance (NOT hardcoded Balanced)
        var (okOff, _) = engine.ToggleGMode();
        Assert.True(okOff);
        Assert.Equal(ProfileId.Performance, engine.GetSettings().ActiveProfile);
        Assert.False(wmi.GameShiftActive);
    }

    [Fact]
    public void ControlEngine_CustomFixedManualFan_OnlySends0x00WhenNeededAndAppliesPerFanBoostWithFloor()
    {
        TimeSpan now = TimeSpan.Zero;
        var wmi = new FakeAwccWmiClient { CpuTempC = 58, GpuTempC = 52, ActiveMode = AwccOpcodes.ModeBalanced };
        var nvml = new FakeNvmlClient { Available = true, TempC = 52 };

        using var engine = CreateEngine(wmi, nvml, new FakePowerPlanController(), new FakePdhMonitor(), new FakeDellServiceController(), () => now);
        engine.Initialize();
        wmi.SetThermalModeCalls.Clear();
        wmi.PerFanBoostCalls.Clear();

        var (ok, _) = engine.UpdateCustomSettings(new CustomProfileSettings
        {
            BiosThermalMode = AwccOpcodes.ModeManual,
            FanMode = CustomFanMode.FixedPercent,
            FixedCpuFanPercent = 40,
            FixedGpuFanPercent = 65,
            SyncFixedFans = false
        }, applyImmediately: true);

        Assert.True(ok);
        Assert.Single(wmi.SetThermalModeCalls, m => m == AwccOpcodes.ModeManual);
        Assert.Contains((40, 65), wmi.PerFanBoostCalls);

        // Tick at same cool temp while BIOS mode is already 0x00 -> MUST NOT re-send 0x00
        now = TimeSpan.FromSeconds(1);
        engine.TickSafetyAndTelemetry();
        Assert.Single(wmi.SetThermalModeCalls, m => m == AwccOpcodes.ModeManual);

        // Raise CPU to 86C -> mandatory 85% floor overrides both 40% and 65%
        wmi.CpuTempC = 86;
        now = TimeSpan.FromSeconds(2);
        engine.TickSafetyAndTelemetry();
        Assert.Equal((85, 85), wmi.PerFanBoostCalls[^1]);
    }

    [Fact]
    public void ControlEngine_StartupLateWmiReadiness_ReappliesPersistedProfileAutomatically()
    {
        TimeSpan now = TimeSpan.Zero;
        var wmi = new FakeAwccWmiClient { WmiAvailable = false, CpuTempC = 50, GpuTempC = 45 };
        var nvml = new FakeNvmlClient { Available = true, TempC = 45 };

        // Pre-seed settings.json with Performance profile
        File.WriteAllText(_settingsPath, IpcProtocol.Serialize(new Core.Config.ServicePersistedSettings
        {
            ActiveProfile = ProfileId.Performance,
            LastNonGModeProfile = ProfileId.Performance
        }));

        using var engine = CreateEngine(wmi, nvml, new FakePowerPlanController(), new FakePdhMonitor(), new FakeDellServiceController(), () => now);
        engine.Initialize();
        Assert.Empty(wmi.SetThermalModeCalls);

        // WMI finishes starting 2s later -> next tick automatically applies persisted Performance (0xA1)
        wmi.WmiAvailable = true;
        now = TimeSpan.FromSeconds(2);
        engine.TickSafetyAndTelemetry();

        Assert.Contains(AwccOpcodes.ModePerformance, wmi.SetThermalModeCalls);
        Assert.Equal(ProfileId.Performance, engine.GetSettings().ActiveProfile);
    }

    [Fact]
    public void ControlEngine_TriggerManualFailSafe_ResetsEmergencyLatchAndShutdownIsIdempotent()
    {
        TimeSpan now = TimeSpan.Zero;
        var wmi = new FakeAwccWmiClient { CpuTempC = 95, GpuTempC = 70 };
        var nvml = new FakeNvmlClient { Available = true, TempC = 70 };

        using var engine = CreateEngine(wmi, nvml, new FakePowerPlanController(), new FakePdhMonitor(), new FakeDellServiceController(), () => now);
        engine.Initialize();

        now = TimeSpan.FromSeconds(3);
        engine.TickSafetyAndTelemetry();
        Assert.True(engine.GetLatestTelemetry().Safety.EmergencyOverrideActive);

        // Manual fail-safe resets safety state and does not permanently suppress future emergency protection
        engine.TriggerManualFailSafe();
        Assert.Equal(ProfileId.Balanced, engine.GetSettings().ActiveProfile);

        now = TimeSpan.FromSeconds(4);
        engine.TickSafetyAndTelemetry();
        now = TimeSpan.FromSeconds(7);
        engine.TickSafetyAndTelemetry();
        Assert.True(engine.GetLatestTelemetry().Safety.EmergencyOverrideActive);

        // Shutdown fail-safe is idempotent (only executes hardware fail-safe once)
        int before = wmi.FailSafeCount;
        engine.ApplyShutdownFailSafe();
        engine.ApplyShutdownFailSafe();
        Assert.Equal(before + 1, wmi.FailSafeCount);
    }

    [Fact]
    public async Task ControlEngine_SlowDellServiceStop_DoesNotBlockSafetyTicks()
    {
        TimeSpan now = TimeSpan.Zero;
        var wmi = new FakeAwccWmiClient { CpuTempC = 60, GpuTempC = 50 };
        var nvml = new FakeNvmlClient { Available = true, TempC = 50 };
        using var gate = new ManualResetEventSlim(false);
        using var entered = new ManualResetEventSlim(false);
        var dell = new FakeDellServiceController
        {
            OnDisable = () =>
            {
                entered.Set();
                gate.Wait(TimeSpan.FromSeconds(5));
            }
        };

        using var engine = CreateEngine(wmi, nvml, new FakePowerPlanController(), new FakePdhMonitor(), dell, () => now);
        engine.Initialize();

        var disableTask = Task.Run(() => engine.DisableConflictingDellServices());
        Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));

        // Safety tick MUST complete immediately while Dell service stop is blocked in SCM
        var tickTask = Task.Run(() =>
        {
            now = TimeSpan.FromSeconds(1);
            engine.TickSafetyAndTelemetry();
        });

        var completed = await Task.WhenAny(tickTask, Task.Delay(TimeSpan.FromSeconds(2)));
        gate.Set();
        await disableTask;

        Assert.Same(tickTask, completed);
    }

    private ControlEngine CreateEngine(
        IAwccWmiClient wmi,
        INvmlClient nvml,
        IPowerPlanController power,
        IPdhCpuAndBatteryMonitor pdh,
        IDellServiceController dell,
        Func<TimeSpan> clock)
        => new(NullLogger<ControlEngine>.Instance, wmi, nvml, power, pdh, dell, clock, _settingsPath);

    private sealed class FakeAwccWmiClient : IAwccWmiClient
    {
        public bool WmiAvailable { get; set; } = true;
        public int? CpuTempC { get; set; } = 55;
        public int? GpuTempC { get; set; } = 48;
        public byte ActiveMode { get; set; } = AwccOpcodes.ModeBalanced;
        public bool GameShiftActive { get; set; }
        public int FailSafeCount { get; private set; }
        public List<byte> SetThermalModeCalls { get; } = [];
        public List<(int Cpu, int Gpu)> PerFanBoostCalls { get; } = [];

        public HardwareDiscovery Discovery => new(
            WmiAvailable, 0x04000202u, [0x32u, 0x33u], [0x101u, 0x106u],
            [0xA0, 0xA1, 0xA3, 0xA5], false, string.Empty, true, WmiAvailable ? null : "Offline");

        public HardwareDiscovery InitializeAndDiscover() => Discovery;

        public AwccReadResult ReadTelemetry() => WmiAvailable
            ? new AwccReadResult(true, [], [], ActiveMode, GameShiftActive, CpuTempC, GpuTempC, 10, true, null)
            : new AwccReadResult(false, [], [], null, false, null, null, null, false, "Offline");

        public bool SetThermalMode(byte modeId)
        {
            if (!WmiAvailable) return false;
            SetThermalModeCalls.Add(modeId);
            ActiveMode = modeId;
            return true;
        }

        public bool SetFanBoost(uint fanId, int boostPercent) => WmiAvailable;

        public bool SetFanBoostPerFan(int cpuBoostPercent, int gpuBoostPercent)
        {
            if (!WmiAvailable) return false;
            PerFanBoostCalls.Add((cpuBoostPercent, gpuBoostPercent));
            return true;
        }

        public bool SetFanBoostAll(int boostPercent) => SetFanBoostPerFan(boostPercent, boostPercent);

        public bool SetGameShift(bool enable)
        {
            if (!WmiAvailable) return false;
            GameShiftActive = enable;
            return true;
        }

        public bool TrySetTccOffset(int offsetC) => WmiAvailable;

        public void RestoreBiosAutoFailSafe()
        {
            FailSafeCount++;
            GameShiftActive = false;
            ActiveMode = AwccOpcodes.ModeBalanced;
        }

        public void Dispose() { }
    }

    private sealed class FakeNvmlClient : INvmlClient
    {
        public bool Available { get; set; } = true;
        public bool DeviceAsleep { get; set; }
        public int? TempC { get; set; } = 48;
        public int? LockedClock { get; private set; }

        public bool IsAvailable => Available && !DeviceAsleep;
        public bool IsDeviceAsleep => DeviceAsleep;
        public string GpuName => "NVIDIA GeForce RTX 4050 Laptop GPU";

        public bool Initialize() => Available;

        public GpuTelemetry ReadTelemetry()
            => new(GpuName, Available ? TempC : null, Available ? 15.0 : null, 140.0, 1500, 7000, 10, LockedClock, Available && TempC.HasValue);

        public bool TrySetLockedGraphicsClock(int maxClockMHz)
        {
            if (!Available) return false;
            LockedClock = maxClockMHz;
            return true;
        }

        public bool TryResetLockedGraphicsClock()
        {
            LockedClock = null;
            return Available;
        }

        public void Dispose() { }
    }

    private sealed class FakePowerPlanController : IPowerPlanController
    {
        public bool ApplyCpuPowerSettings(int boostMode, int eppPCore, int eppECore, int cpuMaxFreqMHz) => true;
        public ActiveCpuPowerSettings ReadActiveCpuPowerSettings(bool powerOnline) => new(4, 45, 50, 0);
    }

    private sealed class FakePdhMonitor : IPdhCpuAndBatteryMonitor
    {
        public (double EffectiveClockGHz, double UtilizationPercent, double BaseClockMHz) ReadCpuMetrics() => (3.2, 20.0, 2400.0);
        public BatteryTelemetry ReadBattery() => new(80, true, false, false, 50000, 62000);
        public void Dispose() { }
    }

    private sealed class FakeDellServiceController : IDellServiceController
    {
        public Action? OnDisable { get; set; }

        public DellServicesSnapshot GetStatus() => new([], false, "OK");

        public (bool Success, string? Error, DellServicesSnapshot Snapshot) DisableConflictingServices()
        {
            OnDisable?.Invoke();
            return (true, null, GetStatus());
        }

        public (bool Success, string? Error, DellServicesSnapshot Snapshot) RestoreServices()
            => (true, null, GetStatus());
    }
}
