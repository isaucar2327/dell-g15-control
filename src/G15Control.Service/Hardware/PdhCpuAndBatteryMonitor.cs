using System.Diagnostics;
using G15Control.Core.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Management.Infrastructure;

namespace G15Control.Service.Hardware;

public sealed class PdhCpuAndBatteryMonitor : IPdhCpuAndBatteryMonitor
{
    private readonly ILogger<PdhCpuAndBatteryMonitor> _logger;
    private readonly object _lock = new();
    private readonly PerformanceCounter? _perfCounter;
    private readonly PerformanceCounter? _utilCounter;
    private readonly PerformanceCounter? _freqCounter;
    private CimSession? _wmiSession;
    private int? _cachedFullChargeMWh;
    private bool _disposed;

    public PdhCpuAndBatteryMonitor(ILogger<PdhCpuAndBatteryMonitor> logger)
    {
        _logger = logger;

        try
        {
            _perfCounter = new PerformanceCounter("Processor Information", "% Processor Performance", "_Total", readOnly: true);
            _utilCounter = new PerformanceCounter("Processor Information", "% Processor Utility", "_Total", readOnly: true);
            _freqCounter = new PerformanceCounter("Processor Information", "Processor Frequency", "_Total", readOnly: true);

            // Prime first counter sample
            _ = _perfCounter.NextValue();
            _ = _utilCounter.NextValue();
            _ = _freqCounter.NextValue();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "PDH CPU sayaçları başlatılamadı.");
        }

        TryEnsureWmiSessionNoLock();
    }

    public (double EffectiveClockGHz, double UtilizationPercent, double BaseClockMHz) ReadCpuMetrics()
    {
        lock (_lock)
        {
            if (_disposed)
                return (0.0, 0.0, 2400.0);

            try
            {
                double baseMHz = _freqCounter?.NextValue() ?? 2400.0;
                if (baseMHz < 500.0) baseMHz = 2400.0;

                double perfPct = _perfCounter?.NextValue() ?? 100.0;
                double utilPct = Math.Clamp(_utilCounter?.NextValue() ?? 0.0, 0.0, 100.0);
                double effectiveGHz = Math.Round((baseMHz * (perfPct / 100.0)) / 1000.0, 2);

                return (effectiveGHz, Math.Round(utilPct, 1), Math.Round(baseMHz, 0));
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "PDH CPU okuma hatası.");
                return (0.0, 0.0, 2400.0);
            }
        }
    }

    public BatteryTelemetry ReadBattery()
    {
        lock (_lock)
        {
            if (_disposed)
                return new BatteryTelemetry(null, false, false, false, null, _cachedFullChargeMWh);

            if (!TryEnsureWmiSessionNoLock() || _wmiSession is null)
                return new BatteryTelemetry(null, false, false, false, null, _cachedFullChargeMWh);

            try
            {
                if (!_cachedFullChargeMWh.HasValue)
                {
                    using var fullInst = _wmiSession.EnumerateInstances(@"root\WMI", "BatteryFullChargedCapacity").FirstOrDefault();
                    if (fullInst?.CimInstanceProperties["FullChargedCapacity"]?.Value is object fv)
                    {
                        int fullVal = Convert.ToInt32(fv);
                        if (fullVal > 0) _cachedFullChargeMWh = fullVal;
                    }
                }

                using var statusInst = _wmiSession.EnumerateInstances(@"root\WMI", "BatteryStatus").FirstOrDefault();
                if (statusInst is null)
                    return new BatteryTelemetry(null, false, false, false, null, _cachedFullChargeMWh);

                bool powerOnline = Convert.ToBoolean(statusInst.CimInstanceProperties["PowerOnline"]?.Value ?? false);
                bool charging = Convert.ToBoolean(statusInst.CimInstanceProperties["Charging"]?.Value ?? false);
                bool discharging = Convert.ToBoolean(statusInst.CimInstanceProperties["Discharging"]?.Value ?? false);

                int? remaining = statusInst.CimInstanceProperties["RemainingCapacity"]?.Value is object rv
                    ? Convert.ToInt32(rv)
                    : null;

                int? pct = null;
                if (remaining.HasValue && _cachedFullChargeMWh is > 0)
                    pct = Math.Clamp((int)Math.Round((double)remaining.Value / _cachedFullChargeMWh.Value * 100.0), 0, 100);

                return new BatteryTelemetry(pct, powerOnline, charging, discharging, remaining, _cachedFullChargeMWh);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Pil WMI okuma hatası; oturum yenilenecek.");
                ResetWmiSessionNoLock();
                return new BatteryTelemetry(null, false, false, false, null, _cachedFullChargeMWh);
            }
        }
    }

    private bool TryEnsureWmiSessionNoLock()
    {
        if (_wmiSession is not null)
            return true;

        try
        {
            _wmiSession = CimSession.Create(null);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Pil WMI oturumu başlatılamadı.");
            return false;
        }
    }

    private void ResetWmiSessionNoLock()
    {
        _wmiSession?.Dispose();
        _wmiSession = null;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _perfCounter?.Dispose();
            _utilCounter?.Dispose();
            _freqCounter?.Dispose();
            ResetWmiSessionNoLock();
            _disposed = true;
        }
    }
}
