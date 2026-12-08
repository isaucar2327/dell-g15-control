using System.Runtime.InteropServices;
using System.Text;
using G15Control.Core.Models;
using Microsoft.Extensions.Logging;

namespace G15Control.Service.Hardware;

public sealed class NvmlClient : INvmlClient
{
    private const int NvmlSuccess = 0;
    private const int NvmlErrorUninitialized = 1;
    private const int NvmlErrorNotSupported = 3;
    private const int NvmlErrorGpuIsLost = 15;
    private const int NvmlErrorResetRequired = 25;
    private const int NvmlErrorOperatingSystem = 26;

    private const int NvmlTemperatureGpu = 0;
    private const int NvmlClockGraphics = 0;
    private const int NvmlClockMem = 2;
    private const uint MinLockedClockMHz = 210u;

    private readonly ILogger<NvmlClient> _logger;
    private readonly object _lock = new();

    private bool _initialized;
    private bool _deviceAsleep;
    private IntPtr _device = IntPtr.Zero;
    private string _gpuName = "NVIDIA GPU";
    private int? _lockedMaxClockMHz;
    private bool _disposed;

    public NvmlClient(ILogger<NvmlClient> logger)
    {
        _logger = logger;
    }

    public bool IsAvailable
    {
        get { lock (_lock) return !_disposed && _initialized && _device != IntPtr.Zero && !_deviceAsleep; }
    }

    public bool IsDeviceAsleep
    {
        get { lock (_lock) return _deviceAsleep; }
    }

    public string GpuName
    {
        get { lock (_lock) return _gpuName; }
    }

    public bool Initialize()
    {
        lock (_lock)
        {
            if (_disposed) return false;
            if (_initialized && _device != IntPtr.Zero)
                return true;

            try
            {
                if (!_initialized)
                {
                    int initRc = NativeMethods.nvmlInit_v2();
                    if (initRc != NvmlSuccess)
                    {
                        _logger.LogWarning("nvmlInit_v2 hata kodu: {Code}", initRc);
                        return false;
                    }
                    _initialized = true;
                }

                int rc = NativeMethods.nvmlDeviceGetHandleByIndex_v2(0, out _device);
                if (rc != NvmlSuccess || _device == IntPtr.Zero)
                {
                    _logger.LogWarning("nvmlDeviceGetHandleByIndex_v2(0) hata kodu: {Code}", rc);
                    _deviceAsleep = rc is NvmlErrorGpuIsLost or NvmlErrorNotSupported or NvmlErrorOperatingSystem;
                    ShutdownNoLock();
                    return false;
                }

                var sb = new StringBuilder(96);
                if (NativeMethods.nvmlDeviceGetName(_device, sb, (uint)sb.Capacity) == NvmlSuccess)
                    _gpuName = sb.ToString();

                _deviceAsleep = false;
                _logger.LogInformation("NVML başlatıldı: {GpuName}", _gpuName);
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "nvml.dll başlatılamadı.");
                ShutdownNoLock();
                return false;
            }
        }
    }

    public GpuTelemetry ReadTelemetry()
    {
        lock (_lock)
        {
            if (_disposed)
                return new GpuTelemetry(_gpuName, null, null, null, null, null, null, _lockedMaxClockMHz, false);

            if (!_initialized || _device == IntPtr.Zero)
            {
                if (!Initialize())
                {
                    return new GpuTelemetry(_gpuName, null, null, null, null, null, null, _lockedMaxClockMHz, false);
                }
            }

            try
            {
                int rcTemp = NativeMethods.nvmlDeviceGetTemperature(_device, NvmlTemperatureGpu, out uint temp);
                if (rcTemp is NvmlErrorGpuIsLost or NvmlErrorUninitialized or NvmlErrorResetRequired or NvmlErrorOperatingSystem)
                {
                    _logger.LogWarning("NVML GPU bağlantısı kesildi / D3Cold / TDR (rc={Code}); oturum yenilenecek.", rcTemp);
                    _deviceAsleep = rcTemp is NvmlErrorGpuIsLost or NvmlErrorOperatingSystem;
                    ShutdownNoLock();
                    return new GpuTelemetry(_gpuName, null, null, null, null, null, null, _lockedMaxClockMHz, false);
                }

                if (rcTemp == NvmlErrorNotSupported)
                {
                    _deviceAsleep = true;
                    return new GpuTelemetry(_gpuName, null, null, null, null, null, null, _lockedMaxClockMHz, false);
                }

                int? tempC = rcTemp == NvmlSuccess ? (int)temp : null;
                if (tempC.HasValue)
                    _deviceAsleep = false;

                double? powerW = NativeMethods.nvmlDeviceGetPowerUsage(_device, out uint powerMw) == NvmlSuccess
                    ? Math.Round(powerMw / 1000.0, 1)
                    : null;

                double? enforcedW = NativeMethods.nvmlDeviceGetEnforcedPowerLimit(_device, out uint enfMw) == NvmlSuccess
                    ? Math.Round(enfMw / 1000.0, 1)
                    : null;

                int? gfxClock = NativeMethods.nvmlDeviceGetClockInfo(_device, NvmlClockGraphics, out uint gc) == NvmlSuccess
                    ? (int)gc
                    : null;

                int? memClock = NativeMethods.nvmlDeviceGetClockInfo(_device, NvmlClockMem, out uint mc) == NvmlSuccess
                    ? (int)mc
                    : null;

                int? utilGpu = NativeMethods.nvmlDeviceGetUtilizationRates(_device, out var util) == NvmlSuccess
                    ? (int)util.Gpu
                    : null;

                return new GpuTelemetry(
                    Name: _gpuName,
                    TemperatureC: tempC,
                    PowerWatts: powerW,
                    EnforcedPowerLimitWatts: enforcedW,
                    GraphicsClockMHz: gfxClock,
                    MemoryClockMHz: memClock,
                    UtilizationPercent: utilGpu,
                    LockedMaxClockMHz: _lockedMaxClockMHz,
                    IsAvailable: tempC.HasValue);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "NVML telemetri okuma hatası.");
                ShutdownNoLock();
                return new GpuTelemetry(_gpuName, null, null, null, null, null, null, _lockedMaxClockMHz, false);
            }
        }
    }

    public bool TrySetLockedGraphicsClock(int maxClockMHz)
    {
        lock (_lock)
        {
            if (_disposed) return false;
            if (!_initialized || _device == IntPtr.Zero)
            {
                if (!Initialize()) return false;
            }

            try
            {
                int clamped = Math.Clamp(maxClockMHz, CustomProfileSettings.MinGpuClockMHz, CustomProfileSettings.MaxGpuClockMHz);
                int rc = NativeMethods.nvmlDeviceSetGpuLockedClocks(_device, MinLockedClockMHz, (uint)clamped);
                if (rc == NvmlSuccess)
                {
                    _lockedMaxClockMHz = clamped;
                    _logger.LogInformation("NVML GPU saat kilidi uygulandı: {Min}..{Max} MHz", MinLockedClockMHz, clamped);
                    return true;
                }

                if (rc is NvmlErrorGpuIsLost or NvmlErrorUninitialized or NvmlErrorResetRequired)
                    ShutdownNoLock();

                _logger.LogWarning("nvmlDeviceSetGpuLockedClocks({Max} MHz) desteklenmedi/reddedildi (rc={Code}); güvenli yoksayıldı.", clamped, rc);
                return false;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "NVML saat kilidi istisnası; güvenli yoksayıldı.");
                return false;
            }
        }
    }

    public bool TryResetLockedGraphicsClock()
    {
        lock (_lock)
        {
            if (_disposed) return false;
            if (!_initialized || _device == IntPtr.Zero)
            {
                if (!Initialize()) return false;
            }

            try
            {
                int rc = NativeMethods.nvmlDeviceResetGpuLockedClocks(_device);
                if (rc == NvmlSuccess)
                {
                    _lockedMaxClockMHz = null;
                    return true;
                }

                if (rc is NvmlErrorGpuIsLost or NvmlErrorUninitialized or NvmlErrorResetRequired)
                    ShutdownNoLock();

                _logger.LogWarning("nvmlDeviceResetGpuLockedClocks başarısız (rc={Code}).", rc);
                return false;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "NVML saat kilidi sıfırlama hatası.");
                return false;
            }
        }
    }

    private void ShutdownNoLock()
    {
        if (_initialized)
        {
            try { NativeMethods.nvmlShutdown(); } catch { /* ignore */ }
            _initialized = false;
        }
        _device = IntPtr.Zero;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            ShutdownNoLock();
            _disposed = true;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlUtilization
    {
        public uint Gpu;
        public uint Memory;
    }

    private static class NativeMethods
    {
        private const string NvmlDll = "nvml.dll";

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl)]
        public static extern int nvmlInit_v2();

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl)]
        public static extern int nvmlShutdown();

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl)]
        public static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        public static extern int nvmlDeviceGetName(IntPtr device, StringBuilder name, uint length);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl)]
        public static extern int nvmlDeviceGetTemperature(IntPtr device, int sensorType, out uint temp);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl)]
        public static extern int nvmlDeviceGetPowerUsage(IntPtr device, out uint powerMw);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl)]
        public static extern int nvmlDeviceGetEnforcedPowerLimit(IntPtr device, out uint limitMw);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl)]
        public static extern int nvmlDeviceGetClockInfo(IntPtr device, int clockType, out uint clockMHz);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl)]
        public static extern int nvmlDeviceGetUtilizationRates(IntPtr device, out NvmlUtilization utilization);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl)]
        public static extern int nvmlDeviceSetGpuLockedClocks(IntPtr device, uint minGpuClockMHz, uint maxGpuClockMHz);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(NvmlDll, CallingConvention = CallingConvention.Cdecl)]
        public static extern int nvmlDeviceResetGpuLockedClocks(IntPtr device);
    }
}
