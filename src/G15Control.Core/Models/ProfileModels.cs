using G15Control.Core.Constants;

namespace G15Control.Core.Models;

public enum ProfileId
{
    PowerSaver = 0,
    Balanced = 1,
    Performance = 2,
    UltraGMode = 3,
    Custom = 4
}

public enum CustomFanMode
{
    Curve = 0,
    FixedPercent = 1
}

public sealed record FanCurvePoint(int TempC, int BoostPercent);

public sealed record CustomProfileSettings
{
    public const int MinGpuClockMHz = 1200;
    public const int MaxGpuClockMHz = 3105;
    public const int MinTccOffset = 0;
    public const int MaxTccOffset = 15;

    public static readonly byte[] AllowedBiosModes =
    [
        AwccOpcodes.ModeBatterySaver,
        AwccOpcodes.ModeQuiet,
        AwccOpcodes.ModeBalanced,
        AwccOpcodes.ModePerformance,
        AwccOpcodes.ModeManual
    ];

    public byte BiosThermalMode { get; init; } = AwccOpcodes.ModeManual;
    public int CpuBoostMode { get; init; } = 4; // Efficient Aggressive
    public int EppPCore { get; init; } = 35;
    public int EppECore { get; init; } = 45;
    public int CpuMaxFreqMHz { get; init; } = 0; // 0 = unlimited
    public int? GpuMaxClockMHz { get; init; } = null; // null = unlocked
    public int TccOffsetC { get; init; } = 10; // 90 C default ceiling
    public CustomFanMode FanMode { get; init; } = CustomFanMode.Curve;
    public int FixedCpuFanPercent { get; init; } = 60;
    public int FixedGpuFanPercent { get; init; } = 60;
    public bool SyncFixedFans { get; init; } = true;
    public List<FanCurvePoint> FanCurve { get; init; } = DefaultCurve();

    public static List<FanCurvePoint> DefaultCurve() =>
    [
        new(40, 20),
        new(55, 35),
        new(70, 55),
        new(80, 75),
        new(90, 95)
    ];

    public CustomProfileSettings Normalize()
    {
        byte mode = AllowedBiosModes.Contains(BiosThermalMode)
            ? BiosThermalMode
            : AwccOpcodes.ModeBalanced;

        int? gpuClock = GpuMaxClockMHz.HasValue
            ? Math.Clamp(GpuMaxClockMHz.Value, MinGpuClockMHz, MaxGpuClockMHz)
            : null;

        int cpuFreq = CpuMaxFreqMHz <= 0 ? 0 : Math.Clamp(CpuMaxFreqMHz, 1200, 5200);

        var sourceCurve = (FanCurve is { Count: > 0 } ? FanCurve : DefaultCurve())
            .Select(p => new FanCurvePoint(
                Math.Clamp(p.TempC, 30, 100),
                Math.Clamp(p.BoostPercent, 0, 100)))
            .GroupBy(p => p.TempC)
            .Select(g => g.Last())
            .OrderBy(p => p.TempC)
            .ToList();

        CustomFanMode fanMode = Enum.IsDefined(FanMode) ? FanMode : CustomFanMode.Curve;
        int fixedCpu = Math.Clamp(FixedCpuFanPercent, 0, 100);
        int fixedGpu = SyncFixedFans ? fixedCpu : Math.Clamp(FixedGpuFanPercent, 0, 100);

        return new CustomProfileSettings
        {
            BiosThermalMode = mode,
            CpuBoostMode = Math.Clamp(CpuBoostMode, 0, 6),
            EppPCore = Math.Clamp(EppPCore, 0, 100),
            EppECore = Math.Clamp(EppECore, 0, 100),
            CpuMaxFreqMHz = cpuFreq,
            GpuMaxClockMHz = gpuClock,
            TccOffsetC = Math.Clamp(TccOffsetC, MinTccOffset, MaxTccOffset),
            FanMode = fanMode,
            FixedCpuFanPercent = fixedCpu,
            FixedGpuFanPercent = fixedGpu,
            SyncFixedFans = SyncFixedFans,
            FanCurve = sourceCurve
        };
    }
}

public sealed record ProfileDefinition(
    ProfileId Id,
    string Name,
    string Description,
    byte PreferredBiosMode,
    byte? FallbackBiosMode,
    bool EnableGameShift,
    int CpuBoostMode,
    int EppPCore,
    int EppECore,
    int CpuMaxFreqMHz,
    int? GpuMaxClockMHz,
    int? TccOffsetC,
    bool UseCustomFanCurve);

public static class ProfileCatalog
{
    public static ProfileDefinition GetDefinition(ProfileId id, CustomProfileSettings? custom = null)
    {
        return id switch
        {
            ProfileId.PowerSaver => new ProfileDefinition(
                Id: ProfileId.PowerSaver,
                Name: "Güç Tasarrufu",
                Description: "Sessiz ve düşük tüketim (0xA5/0xA3, Boost Kapalı, TCC 85°C, RTX 1350 MHz)",
                PreferredBiosMode: AwccOpcodes.ModeBatterySaver,
                FallbackBiosMode: AwccOpcodes.ModeQuiet,
                EnableGameShift: false,
                CpuBoostMode: 0,
                EppPCore: 85,
                EppECore: 90,
                CpuMaxFreqMHz: 0,
                GpuMaxClockMHz: 1350,
                TccOffsetC: 15,
                UseCustomFanCurve: false),

            ProfileId.Balanced => new ProfileDefinition(
                Id: ProfileId.Balanced,
                Name: "Dengeli",
                Description: "Günlük kullanım ve BIOS otomatik fan kontrolü (0xA0, TCC 90°C)",
                PreferredBiosMode: AwccOpcodes.ModeBalanced,
                FallbackBiosMode: null,
                EnableGameShift: false,
                CpuBoostMode: 4,
                EppPCore: 45,
                EppECore: 50,
                CpuMaxFreqMHz: 0,
                GpuMaxClockMHz: null,
                TccOffsetC: 10,
                UseCustomFanCurve: false),

            ProfileId.Performance => new ProfileDefinition(
                Id: ProfileId.Performance,
                Name: "Performans",
                Description: "Ana Oyun Modu: 0xA1 akıllı fan ömrü + 140W RTX serbest + TCC 90°C",
                PreferredBiosMode: AwccOpcodes.ModePerformance,
                FallbackBiosMode: AwccOpcodes.ModeBalanced,
                EnableGameShift: false,
                CpuBoostMode: 2,
                EppPCore: 15,
                EppECore: 25,
                CpuMaxFreqMHz: 0,
                GpuMaxClockMHz: null,
                TccOffsetC: 10,
                UseCustomFanCurve: false),

            ProfileId.UltraGMode => new ProfileDefinition(
                Id: ProfileId.UltraGMode,
                Name: "Ultra / G-Mode",
                Description: "Maksimum fan + GameShift + Dynamic Boost 140W + TCC 95°C (0xAB)",
                PreferredBiosMode: AwccOpcodes.ModeGMode,
                FallbackBiosMode: AwccOpcodes.ModePerformance,
                EnableGameShift: true,
                CpuBoostMode: 2,
                EppPCore: 0,
                EppECore: 0,
                CpuMaxFreqMHz: 0,
                GpuMaxClockMHz: null,
                TccOffsetC: 5,
                UseCustomFanCurve: false),

            ProfileId.Custom => BuildCustom(custom),
            _ => GetDefinition(ProfileId.Balanced)
        };
    }

    private static ProfileDefinition BuildCustom(CustomProfileSettings? custom)
    {
        var c = (custom ?? new CustomProfileSettings()).Normalize();
        return new ProfileDefinition(
            Id: ProfileId.Custom,
            Name: "Özel",
            Description: "Kullanıcı eğrisi, EPP, Boost, GPU saat kilidi ve zorunlu güvenlik tabanı",
            PreferredBiosMode: c.BiosThermalMode,
            FallbackBiosMode: AwccOpcodes.ModeBalanced,
            EnableGameShift: false,
            CpuBoostMode: c.CpuBoostMode,
            EppPCore: c.EppPCore,
            EppECore: c.EppECore,
            CpuMaxFreqMHz: c.CpuMaxFreqMHz,
            GpuMaxClockMHz: c.GpuMaxClockMHz,
            TccOffsetC: c.TccOffsetC,
            UseCustomFanCurve: c.BiosThermalMode == AwccOpcodes.ModeManual);
    }

    public static byte ResolveBiosMode(ProfileDefinition profile, IReadOnlyCollection<byte>? discoveredModes)
    {
        if (profile.PreferredBiosMode is AwccOpcodes.ModeGMode or AwccOpcodes.ModeManual)
            return profile.PreferredBiosMode;

        if (discoveredModes is null || discoveredModes.Count == 0)
            return profile.PreferredBiosMode;

        if (discoveredModes.Contains(profile.PreferredBiosMode))
            return profile.PreferredBiosMode;

        if (profile.FallbackBiosMode.HasValue && discoveredModes.Contains(profile.FallbackBiosMode.Value))
            return profile.FallbackBiosMode.Value;

        return discoveredModes.Contains(AwccOpcodes.ModeBalanced)
            ? AwccOpcodes.ModeBalanced
            : discoveredModes.First();
    }

    /// <summary>
    /// On Windows boot / service start: restores the last persisted profile automatically,
    /// EXCEPT Ultra/G-Mode safely downgrades to Balanced so fans do not start at 100%.
    /// </summary>
    public static ProfileId ResolveStartupProfile(ProfileId persistedProfile)
        => persistedProfile == ProfileId.UltraGMode ? ProfileId.Balanced : persistedProfile;

    /// <summary>
    /// Resolves G-Key / hotkey toggle target:
    /// if currently in Ultra/G-Mode, returns to the previous non-G-Mode profile (fallback: Balanced);
    /// otherwise activates Ultra/G-Mode.
    /// </summary>
    public static ProfileId ResolveGModeToggleTarget(ProfileId currentProfile, ProfileId? lastNonGModeProfile)
    {
        if (currentProfile == ProfileId.UltraGMode)
        {
            return lastNonGModeProfile is ProfileId prev && prev != ProfileId.UltraGMode
                ? prev
                : ProfileId.Balanced;
        }

        return ProfileId.UltraGMode;
    }
}
