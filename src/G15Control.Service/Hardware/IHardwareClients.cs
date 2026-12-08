using G15Control.Core.Models;

namespace G15Control.Service.Hardware;

public interface IAwccWmiClient : IDisposable
{
    HardwareDiscovery Discovery { get; }
    HardwareDiscovery InitializeAndDiscover();
    AwccReadResult ReadTelemetry();
    bool SetThermalMode(byte modeId);
    bool SetFanBoost(uint fanId, int boostPercent);
    bool SetFanBoostPerFan(int cpuBoostPercent, int gpuBoostPercent);
    bool SetFanBoostAll(int boostPercent);
    bool SetGameShift(bool enable);
    bool TrySetTccOffset(int offsetC);
    void RestoreBiosAutoFailSafe();
}

public interface INvmlClient : IDisposable
{
    bool IsAvailable { get; }
    bool IsDeviceAsleep { get; }
    string GpuName { get; }
    bool Initialize();
    GpuTelemetry ReadTelemetry();
    bool TrySetLockedGraphicsClock(int maxClockMHz);
    bool TryResetLockedGraphicsClock();
}

public interface IPowerPlanController
{
    bool ApplyCpuPowerSettings(int boostMode, int eppPCore, int eppECore, int cpuMaxFreqMHz);
    ActiveCpuPowerSettings ReadActiveCpuPowerSettings(bool powerOnline);
}

public interface IPdhCpuAndBatteryMonitor : IDisposable
{
    (double EffectiveClockGHz, double UtilizationPercent, double BaseClockMHz) ReadCpuMetrics();
    BatteryTelemetry ReadBattery();
}

public interface IDellServiceController
{
    DellServicesSnapshot GetStatus();
    (bool Success, string? Error, DellServicesSnapshot Snapshot) DisableConflictingServices();
    (bool Success, string? Error, DellServicesSnapshot Snapshot) RestoreServices();
}
