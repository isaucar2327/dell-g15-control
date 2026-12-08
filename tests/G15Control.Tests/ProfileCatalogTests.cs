using G15Control.Core.Constants;
using G15Control.Core.Models;
using Xunit;

namespace G15Control.Tests;

public sealed class ProfileCatalogTests
{
    [Fact]
    public void PowerSaver_Prefers0xA5_AndFallsBackTo0xA3WhenAbsent()
    {
        var profile = ProfileCatalog.GetDefinition(ProfileId.PowerSaver);

        byte withA5 = ProfileCatalog.ResolveBiosMode(profile, [0xA0, 0xA1, 0xA3, 0xA5]);
        byte withoutA5 = ProfileCatalog.ResolveBiosMode(profile, [0xA0, 0xA1, 0xA3]);
        byte onlyBalanced = ProfileCatalog.ResolveBiosMode(profile, [0xA0]);

        Assert.Equal(AwccOpcodes.ModeBatterySaver, withA5);
        Assert.Equal(AwccOpcodes.ModeQuiet, withoutA5);
        Assert.Equal(AwccOpcodes.ModeBalanced, onlyBalanced);
        Assert.Equal(0, profile.CpuBoostMode);
        Assert.Equal(85, profile.EppPCore);
        Assert.Equal(90, profile.EppECore);
        Assert.Equal(15, profile.TccOffsetC);
        Assert.Equal(1350, profile.GpuMaxClockMHz);
    }

    [Fact]
    public void PresetProfiles_MatchExactSpecificationIncludingTccTargets()
    {
        var balanced = ProfileCatalog.GetDefinition(ProfileId.Balanced);
        Assert.Equal(AwccOpcodes.ModeBalanced, balanced.PreferredBiosMode);
        Assert.Equal(4, balanced.CpuBoostMode);
        Assert.Equal(45, balanced.EppPCore);
        Assert.Equal(50, balanced.EppECore);
        Assert.Equal(10, balanced.TccOffsetC); // 90 C
        Assert.Null(balanced.GpuMaxClockMHz);

        var perf = ProfileCatalog.GetDefinition(ProfileId.Performance);
        Assert.Equal(AwccOpcodes.ModePerformance, perf.PreferredBiosMode);
        Assert.False(perf.EnableGameShift);
        Assert.Equal(2, perf.CpuBoostMode);
        Assert.Equal(15, perf.EppPCore);
        Assert.Equal(25, perf.EppECore);
        Assert.Equal(10, perf.TccOffsetC); // 90 C main gaming mode balance
        Assert.Null(perf.GpuMaxClockMHz);

        var ultra = ProfileCatalog.GetDefinition(ProfileId.UltraGMode);
        Assert.Equal(AwccOpcodes.ModeGMode, ultra.PreferredBiosMode);
        Assert.True(ultra.EnableGameShift);
        Assert.Equal(2, ultra.CpuBoostMode);
        Assert.Equal(0, ultra.EppPCore);
        Assert.Equal(0, ultra.EppECore);
        Assert.Equal(5, ultra.TccOffsetC); // 95 C
        Assert.Null(ultra.GpuMaxClockMHz);
    }

    [Theory]
    [InlineData(ProfileId.PowerSaver, ProfileId.PowerSaver)]
    [InlineData(ProfileId.Balanced, ProfileId.Balanced)]
    [InlineData(ProfileId.Performance, ProfileId.Performance)]
    [InlineData(ProfileId.Custom, ProfileId.Custom)]
    [InlineData(ProfileId.UltraGMode, ProfileId.Balanced)] // Reboot safety: never start at 100% G-Mode
    public void ResolveStartupProfile_PersistsAllExceptUltraGMode(ProfileId saved, ProfileId expectedStartup)
    {
        Assert.Equal(expectedStartup, ProfileCatalog.ResolveStartupProfile(saved));
    }

    [Fact]
    public void CustomSettings_Normalize_ClampsOutOfRangeValuesAndSortsCurve()
    {
        var raw = new CustomProfileSettings
        {
            BiosThermalMode = 0xFE,
            CpuBoostMode = 99,
            EppPCore = -10,
            EppECore = 150,
            GpuMaxClockMHz = 500,
            TccOffsetC = 40,
            FanCurve = [new(90, 120), new(40, -5), new(70, 50)]
        };

        var norm = raw.Normalize();

        Assert.Equal(AwccOpcodes.ModeBalanced, norm.BiosThermalMode);
        Assert.Equal(6, norm.CpuBoostMode);
        Assert.Equal(0, norm.EppPCore);
        Assert.Equal(100, norm.EppECore);
        Assert.Equal(CustomProfileSettings.MinGpuClockMHz, norm.GpuMaxClockMHz);
        Assert.Equal(CustomProfileSettings.MaxTccOffset, norm.TccOffsetC);
        Assert.Equal([40, 70, 90], norm.FanCurve.Select(p => p.TempC).ToArray());
        Assert.Equal([0, 50, 100], norm.FanCurve.Select(p => p.BoostPercent).ToArray());
    }

    [Theory]
    [InlineData(ProfileId.Performance, ProfileId.Balanced, ProfileId.UltraGMode)]
    [InlineData(ProfileId.Custom, ProfileId.Balanced, ProfileId.UltraGMode)]
    [InlineData(ProfileId.UltraGMode, ProfileId.Performance, ProfileId.Performance)]
    [InlineData(ProfileId.UltraGMode, ProfileId.Custom, ProfileId.Custom)]
    [InlineData(ProfileId.UltraGMode, ProfileId.UltraGMode, ProfileId.Balanced)]
    [InlineData(ProfileId.UltraGMode, null, ProfileId.Balanced)]
    public void ResolveGModeToggleTarget_TogglesToUltraAndReturnsToPreviousNonGModeProfile(
        ProfileId current, ProfileId? lastNonGMode, ProfileId expected)
    {
        Assert.Equal(expected, ProfileCatalog.ResolveGModeToggleTarget(current, lastNonGMode));
    }

    [Fact]
    public void CustomSettings_Normalize_ClampsFixedFanPercentsAndRespectsSyncFlag()
    {
        var synced = new CustomProfileSettings
        {
            FanMode = CustomFanMode.FixedPercent,
            FixedCpuFanPercent = 120,
            FixedGpuFanPercent = 30,
            SyncFixedFans = true
        }.Normalize();

        Assert.Equal(CustomFanMode.FixedPercent, synced.FanMode);
        Assert.Equal(100, synced.FixedCpuFanPercent);
        Assert.Equal(100, synced.FixedGpuFanPercent);

        var split = new CustomProfileSettings
        {
            FanMode = CustomFanMode.FixedPercent,
            FixedCpuFanPercent = 55,
            FixedGpuFanPercent = 75,
            SyncFixedFans = false
        }.Normalize();

        Assert.Equal(55, split.FixedCpuFanPercent);
        Assert.Equal(75, split.FixedGpuFanPercent);
    }
}
