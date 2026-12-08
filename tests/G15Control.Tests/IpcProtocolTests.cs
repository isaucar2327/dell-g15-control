using G15Control.Core.Ipc;
using G15Control.Core.Models;
using Xunit;

namespace G15Control.Tests;

public sealed class IpcProtocolTests
{
    [Fact]
    public void IpcRequest_RoundTripsCustomSettingsAccurately()
    {
        var req = new IpcRequest(
            Command: IpcCommand.UpdateCustomSettings,
            ProfileId: ProfileId.Custom,
            CustomSettings: new CustomProfileSettings
            {
                BiosThermalMode = 0x00,
                CpuBoostMode = 3,
                EppPCore = 20,
                EppECore = 30,
                GpuMaxClockMHz = 2100,
                TccOffsetC = 10
            });

        string json = IpcProtocol.Serialize(req);
        var restored = IpcProtocol.Deserialize<IpcRequest>(json);

        Assert.NotNull(restored);
        Assert.Equal(IpcCommand.UpdateCustomSettings, restored!.Command);
        Assert.Equal(ProfileId.Custom, restored.ProfileId);
        Assert.Equal(2100, restored.CustomSettings!.GpuMaxClockMHz);
        Assert.Equal(10, restored.CustomSettings.TccOffsetC);
    }

    [Fact]
    public void IpcResponse_RoundTripsFullTelemetryAndLivePowerFields()
    {
        var snapshot = new TelemetrySnapshot(
            TimestampUtc: new DateTimeOffset(2026, 12, 7, 20, 0, 0, TimeSpan.Zero),
            ActiveProfile: ProfileId.Performance,
            ActiveBiosMode: 0xA1,
            GameShiftActive: false,
            Cpu: new CpuTelemetry(52, 3.65, 28.4, 2400, 10, TccSupported: true, ActiveBoostMode: 2, ActiveEppPCore: 15, ActiveEppECore: 25, ActiveCpuMaxFreqMHz: 0),
            Gpu: new GpuTelemetry("NVIDIA GeForce RTX 4050 Laptop GPU", 46, 22.5, 110.0, 2100, 8001, 35, null, true),
            Fans:
            [
                new FanTelemetry(0x32, "CPU Fanı", 1960, 38, 0, 5200, false),
                new FanTelemetry(0x33, "GPU Fanı", 2259, 43, 0, 5200, false)
            ],
            Sensors:
            [
                new SensorTelemetry(0x101, "CPU", 52),
                new SensorTelemetry(0x106, "GPU", 46)
            ],
            Battery: new BatteryTelemetry(64, true, false, false, 41439, 63851),
            Safety: new SafetyStatus(false, null, false, false, "Normal"),
            ServiceHealthy: true,
            LastWarning: null,
            DellConflictDetected: true,
            ConflictingDellServices: ["DellTechHub"]);

        string json = IpcProtocol.Serialize(new IpcResponse(true, Telemetry: snapshot, ActiveProfile: ProfileId.Performance));
        var restored = IpcProtocol.Deserialize<IpcResponse>(json);

        Assert.NotNull(restored);
        Assert.True(restored!.Success);
        Assert.Equal((byte)0xA1, restored.Telemetry!.ActiveBiosMode);
        Assert.Equal(10, restored.Telemetry.Cpu.TccOffsetC);
        Assert.True(restored.Telemetry.Cpu.TccSupported);
        Assert.Equal(2, restored.Telemetry.Cpu.ActiveBoostMode);
        Assert.Equal(15, restored.Telemetry.Cpu.ActiveEppPCore);
        Assert.Equal(25, restored.Telemetry.Cpu.ActiveEppECore);
        Assert.True(restored.Telemetry.DellConflictDetected);
        Assert.Contains("DellTechHub", restored.Telemetry.ConflictingDellServices!);
    }

    [Fact]
    public void IpcResponse_RoundTripsDellServicesSnapshot()
    {
        var dellSnap = new DellServicesSnapshot(
            Services:
            [
                new DellServiceInfo("DellTechHub", "Dell TechHub", DellServiceState.Disabled, "Disabled", true),
                new DellServiceInfo("AWCCService", "AWCCService", DellServiceState.NotInstalled, "Kurulu Değil", true)
            ],
            AnyConflictRunning: false,
            Summary: "Çakışma yok");

        string json = IpcProtocol.Serialize(new IpcResponse(true, DellServices: dellSnap));
        var restored = IpcProtocol.Deserialize<IpcResponse>(json);

        Assert.NotNull(restored?.DellServices);
        Assert.False(restored!.DellServices!.AnyConflictRunning);
        Assert.Equal(2, restored.DellServices.Services.Count);
        Assert.Equal(DellServiceState.Disabled, restored.DellServices.Services[0].State);
    }
}
