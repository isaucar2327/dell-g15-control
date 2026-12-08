namespace G15Control.Core.Models;

public enum DellServiceState
{
    NotInstalled = 0,
    Running = 1,
    Stopped = 2,
    Disabled = 3,
    Unknown = 4
}

public sealed record DellServiceInfo(
    string ServiceName,
    string DisplayName,
    DellServiceState State,
    string StartType,
    bool IsPrimaryConflict);

public sealed record DellServicesSnapshot(
    List<DellServiceInfo> Services,
    bool AnyConflictRunning,
    string Summary);

public sealed record FanTelemetry(
    uint FanId,
    string Name,
    int Rpm,
    int EstimatedPercent,
    int Boost,
    int MaxRpmObserved,
    bool NativePercentSupported);

public sealed record SensorTelemetry(
    uint SensorId,
    string Name,
    int? TemperatureC);

public sealed record CpuTelemetry(
    int? TemperatureC,
    double EffectiveClockGHz,
    double UtilizationPercent,
    double BaseClockMHz,
    int? TccOffsetC,
    bool TccSupported = false,
    int? ActiveBoostMode = null,
    int? ActiveEppPCore = null,
    int? ActiveEppECore = null,
    int? ActiveCpuMaxFreqMHz = null);

public sealed record GpuTelemetry(
    string Name,
    int? TemperatureC,
    double? PowerWatts,
    double? EnforcedPowerLimitWatts,
    int? GraphicsClockMHz,
    int? MemoryClockMHz,
    int? UtilizationPercent,
    int? LockedMaxClockMHz,
    bool IsAvailable);

public sealed record BatteryTelemetry(
    int? ChargePercent,
    bool PowerOnline,
    bool Charging,
    bool Discharging,
    int? RemainingCapacityMWh,
    int? FullChargedCapacityMWh);

public sealed record SafetyStatus(
    bool FloorLockActive,
    int? EnforcedFloorPercent,
    bool EmergencyOverrideActive,
    bool FailSafeBiosAutoActive,
    string StatusText);

public sealed record HardwareDiscovery(
    bool WmiAvailable,
    uint RawCounts,
    List<uint> FanIds,
    List<uint> SensorIds,
    List<byte> SupportedModes,
    bool NvmlAvailable,
    string GpuName,
    bool TccSupported,
    string? ErrorMessage);

public sealed record TelemetrySnapshot(
    DateTimeOffset TimestampUtc,
    ProfileId ActiveProfile,
    byte? ActiveBiosMode,
    bool GameShiftActive,
    CpuTelemetry Cpu,
    GpuTelemetry Gpu,
    List<FanTelemetry> Fans,
    List<SensorTelemetry> Sensors,
    BatteryTelemetry Battery,
    SafetyStatus Safety,
    bool ServiceHealthy,
    string? LastWarning,
    bool DellConflictDetected = false,
    List<string>? ConflictingDellServices = null);
