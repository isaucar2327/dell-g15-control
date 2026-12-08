using System.Runtime.InteropServices;
using G15Control.Core.Constants;
using Microsoft.Extensions.Logging;

namespace G15Control.Service.Hardware;

public sealed record ActiveCpuPowerSettings(
    int? BoostMode,
    int? EppPCore,
    int? EppECore,
    int? MaxFreqMHz);

public sealed class PowerPlanController : IPowerPlanController
{
    private const uint ErrorSuccess = 0;
    private readonly ILogger<PowerPlanController> _logger;

    public PowerPlanController(ILogger<PowerPlanController> logger)
    {
        _logger = logger;
    }

    public bool ApplyCpuPowerSettings(int boostMode, int eppPCore, int eppECore, int cpuMaxFreqMHz)
    {
        try
        {
            Guid scheme = GetActiveSchemeGuid();
            Guid sub = PowerPlanGuids.SubProcessor;

            uint boost = (uint)Math.Clamp(boostMode, 0, 6);
            uint eppP = (uint)Math.Clamp(eppPCore, 0, 100);
            uint eppE = (uint)Math.Clamp(eppECore, 0, 100);
            uint freq = cpuMaxFreqMHz <= 0 ? 0u : (uint)Math.Clamp(cpuMaxFreqMHz, 1200, 5200);

            bool w1 = WriteAcDc(scheme, sub, PowerPlanGuids.PerfBoostMode, boost);
            bool w2 = WriteAcDc(scheme, sub, PowerPlanGuids.PerfEpp, eppP);
            bool w3 = WriteAcDc(scheme, sub, PowerPlanGuids.PerfEpp1, eppE);
            bool w4 = WriteAcDc(scheme, sub, PowerPlanGuids.ProcFreqMax, freq);
            bool w5 = WriteAcDc(scheme, sub, PowerPlanGuids.ProcFreqMax1, freq);

            uint commitRc = NativeMethods.PowerSetActiveScheme(IntPtr.Zero, ref scheme);
            if (commitRc != ErrorSuccess)
            {
                _logger.LogWarning("PowerSetActiveScheme hata kodu: {Code}", commitRc);
                return false;
            }

            bool allOk = w1 && w2 && w3 && w4 && w5;
            if (!allOk)
            {
                _logger.LogWarning(
                    "PowrProf kısmi uygulandı (bazı AC/DC yazımları başarısız): Boost={Boost}, EPP P/E={EppP}/{EppE}%, MaxFreq={Freq} MHz",
                    boost, eppP, eppE, freq);
            }
            else
            {
                _logger.LogInformation(
                    "PowrProf uygulandı: Boost={Boost}, EPP P/E={EppP}/{EppE}%, MaxFreq={Freq} MHz",
                    boost, eppP, eppE, freq);
            }
            return allOk;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "PowrProf CPU güç ayarları uygulanamadı.");
            return false;
        }
    }

    public ActiveCpuPowerSettings ReadActiveCpuPowerSettings(bool powerOnline)
    {
        try
        {
            Guid scheme = GetActiveSchemeGuid();
            Guid sub = PowerPlanGuids.SubProcessor;

            int? boost = ReadValue(scheme, sub, PowerPlanGuids.PerfBoostMode, powerOnline);
            int? eppP = ReadValue(scheme, sub, PowerPlanGuids.PerfEpp, powerOnline);
            int? eppE = ReadValue(scheme, sub, PowerPlanGuids.PerfEpp1, powerOnline);
            int? freq = ReadValue(scheme, sub, PowerPlanGuids.ProcFreqMax, powerOnline);

            return new ActiveCpuPowerSettings(boost, eppP, eppE, freq);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "PowrProf canlı okuma hatası.");
            return new ActiveCpuPowerSettings(null, null, null, null);
        }
    }

    private static int? ReadValue(Guid scheme, Guid subGroup, Guid setting, bool ac)
    {
        uint rc = ac
            ? NativeMethods.PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref subGroup, ref setting, out uint val)
            : NativeMethods.PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref subGroup, ref setting, out val);

        return rc == ErrorSuccess ? (int)val : null;
    }

    private static Guid GetActiveSchemeGuid()
    {
        uint rc = NativeMethods.PowerGetActiveScheme(IntPtr.Zero, out IntPtr ptr);
        if (rc == ErrorSuccess && ptr != IntPtr.Zero)
        {
            try
            {
                return Marshal.PtrToStructure<Guid>(ptr);
            }
            finally
            {
                NativeMethods.LocalFree(ptr);
            }
        }

        return PowerPlanGuids.SchemeBalanced;
    }

    private bool WriteAcDc(Guid scheme, Guid subGroup, Guid setting, uint value)
    {
        uint acRc = NativeMethods.PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref subGroup, ref setting, value);
        uint dcRc = NativeMethods.PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref subGroup, ref setting, value);

        if (acRc != ErrorSuccess || dcRc != ErrorSuccess)
        {
            _logger.LogWarning("PowerWrite({Setting}) başarısız: AC={AcRc}, DC={DcRc}", setting, acRc, dcRc);
            return false;
        }

        return true;
    }

    private static class NativeMethods
    {
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("powrprof.dll", SetLastError = true)]
        public static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("powrprof.dll", SetLastError = true)]
        public static extern uint PowerSetActiveScheme(IntPtr userRootPowerKey, ref Guid schemeGuid);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("powrprof.dll", SetLastError = true)]
        public static extern uint PowerReadACValueIndex(
            IntPtr rootPowerKey,
            ref Guid schemeGuid,
            ref Guid subGroupOfPowerSettingsGuid,
            ref Guid powerSettingGuid,
            out uint acValueIndex);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("powrprof.dll", SetLastError = true)]
        public static extern uint PowerReadDCValueIndex(
            IntPtr rootPowerKey,
            ref Guid schemeGuid,
            ref Guid subGroupOfPowerSettingsGuid,
            ref Guid powerSettingGuid,
            out uint dcValueIndex);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("powrprof.dll", SetLastError = true)]
        public static extern uint PowerWriteACValueIndex(
            IntPtr rootPowerKey,
            ref Guid schemeGuid,
            ref Guid subGroupOfPowerSettingsGuid,
            ref Guid powerSettingGuid,
            uint acValueIndex);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("powrprof.dll", SetLastError = true)]
        public static extern uint PowerWriteDCValueIndex(
            IntPtr rootPowerKey,
            ref Guid schemeGuid,
            ref Guid subGroupOfPowerSettingsGuid,
            ref Guid powerSettingGuid,
            uint dcValueIndex);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("kernel32.dll")]
        public static extern IntPtr LocalFree(IntPtr hMem);
    }
}
