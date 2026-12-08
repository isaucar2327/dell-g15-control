namespace G15Control.Core.Constants;

public static class AwccOpcodes
{
    public const string WmiNamespace = @"root\WMI";
    public const string WmiClassName = "AWCCWmiMethodFunction";

    public const string MethodThermalInformation = "Thermal_Information";
    public const string MethodThermalControl = "Thermal_Control";
    public const string MethodGameShiftStatus = "GameShiftStatus";
    public const string MethodTccControl = "TccControl";

    // Sentinel / error / unsupported return values from Dell BIOS WMI
    public const uint SentinelThreshold = 0xFFFFFFF0u;
    public const uint SentinelUnsupported = 0xFFFFFFFEu;
    public const uint SentinelError = 0xFFFFFFFFu;

    // Thermal_Information sub-opcodes (Byte 0)
    public const byte InfoOpGetCounts = 0x02;
    public const byte InfoOpEnumId = 0x03;
    public const byte InfoOpSensorTemp = 0x04;
    public const byte InfoOpFanRpm = 0x05;
    public const byte InfoOpFanPercent = 0x06;
    public const byte InfoOpFanMaxRpm = 0x09;
    public const byte InfoOpActiveThermalMode = 0x0B;
    public const byte InfoOpFanBoost = 0x0C;

    // Thermal_Control sub-opcodes (Byte 0)
    public const byte ControlOpSetMode = 0x01;
    public const byte ControlOpSetFanBoost = 0x02;

    // GameShiftStatus sub-opcodes
    public const byte GameShiftOpToggle = 0x01;
    public const byte GameShiftOpQuery = 0x02;

    // TccControl sub-opcodes
    public const byte TccOpGet = 0x01;
    public const byte TccOpSet = 0x02;
    public const int BaseTjMaxC = 100;

    // Known Dell G15 / Alienware USTT & G-Mode Thermal Profile IDs
    public const byte ModeManual = 0x00;
    public const byte ModeBalanced = 0xA0;
    public const byte ModePerformance = 0xA1;
    public const byte ModeQuiet = 0xA3;
    public const byte ModeBatterySaver = 0xA5;
    public const byte ModeGMode = 0xAB;

    public static bool IsSentinel(uint value) => value >= SentinelThreshold;

    public static uint? Sanitize(uint value) => IsSentinel(value) ? null : value;

    /// <summary>
    /// Normalizes a sanitized TccControl readback value into a 0..15 C offset.
    /// Supports both offset-form (0..15) and TjMax-ceiling-form (85..100).
    /// </summary>
    public static int? NormalizeTccOffset(uint? sanitizedRaw)
    {
        if (!sanitizedRaw.HasValue) return null;
        uint v = sanitizedRaw.Value;
        if (v <= 15u) return (int)v;
        if (v is >= 85u and <= 100u) return BaseTjMaxC - (int)v;
        return null;
    }

    public static int ComputeTccCeilingC(int offsetC)
        => BaseTjMaxC - Math.Clamp(offsetC, 0, 15);

    /// <summary>
    /// Packs Thermal_Information arg2 supporting both 8-bit fan IDs (0x32, 0x33)
    /// and 16-bit sensor IDs (0x101, 0x106): op | ((id &amp; 0xFFFF) &lt;&lt; 8).
    /// </summary>
    public static uint PackThermalInfo(byte op, uint id = 0)
        => op | ((id & 0xFFFFu) << 8);

    public static (int Fans, int Sensors, int Other, int Modes) UnpackCounts(uint raw)
        => (
            Fans: (int)(raw & 0xFFu),
            Sensors: (int)((raw >> 8) & 0xFFu),
            Other: (int)((raw >> 16) & 0xFFu),
            Modes: (int)((raw >> 24) & 0xFFu)
        );

    public static uint PackThermalControlMode(byte modeId)
        => ControlOpSetMode | ((uint)modeId << 8);

    public static uint PackThermalControlBoost(uint fanId, byte boost)
        => ControlOpSetFanBoost | ((fanId & 0xFFu) << 8) | ((uint)boost << 16);

    public static uint PackTccSet(byte offset)
        => TccOpSet | ((uint)Math.Clamp((int)offset, 0, 15) << 8);

    public static string GetModeName(byte modeId) => modeId switch
    {
        ModeManual => "Manuel (0x00)",
        ModeBalanced => "Dengeli (0xA0)",
        ModePerformance => "Performans (0xA1)",
        ModeQuiet => "Sessiz (0xA3)",
        ModeBatterySaver => "Pil Tasarrufu (0xA5)",
        ModeGMode => "G-Mode (0xAB)",
        _ => $"Bilinmeyen (0x{modeId:X2})"
    };

    public static string GetBoostModeName(int boostMode) => boostMode switch
    {
        0 => "0 — Kapalı (Disabled)",
        1 => "1 — Etkin (Enabled)",
        2 => "2 — Agresif (Aggressive)",
        3 => "3 — Verimli Etkin",
        4 => "4 — Verimli Agresif",
        5 => "5 — Garantili Agresif",
        6 => "6 — Verimli Garantili Agresif",
        _ => $"Mod {boostMode}"
    };

    public static string GetDefaultFanName(uint fanId, int index) => fanId switch
    {
        0x32 => "CPU Fanı",
        0x33 => "GPU Fanı",
        _ => index == 0 ? "CPU Fanı" : index == 1 ? "GPU Fanı" : $"Fan #{index + 1}"
    };

    public static string GetDefaultSensorName(uint sensorId, int index) => sensorId switch
    {
        0x101 or 0x01 => "CPU",
        0x106 or 0x06 => "GPU",
        _ => index == 0 ? "CPU" : index == 1 ? "GPU" : $"Sensör 0x{sensorId:X}"
    };
}
