using System.Diagnostics;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using G15Control.Core.Constants;
using G15Control.Core.Models;
using Microsoft.Extensions.Logging;

namespace G15Control.Service.Hardware;

/// <summary>
/// Manages ONLY explicitly allowlisted conflicting Dell/AWCC services.
/// Intel thermal services (ipfsvc, ipf_uf, ipf_helper, dptftcs) are strictly forbidden and never touched.
/// </summary>
public sealed class DellServiceController : IDellServiceController
{
    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceChangeConfig = 0x0002;
    private const uint ServiceNoChange = 0xFFFFFFFF;
    private const uint ServiceAutoStart = 0x00000002;
    private const uint ServiceDemandStart = 0x00000003;
    private const uint ServiceDisabled = 0x00000004;

    private readonly ILogger<DellServiceController> _logger;
    private readonly object _lock = new();

    public DellServiceController(ILogger<DellServiceController> logger)
    {
        _logger = logger;
    }

    public DellServicesSnapshot GetStatus()
    {
        lock (_lock)
        {
            var list = new List<DellServiceInfo>(DellServicePolicy.ManagedDellServices.Length);
            bool anyConflictRunning = false;

            foreach (string svcName in DellServicePolicy.ManagedDellServices)
            {
                if (!DellServicePolicy.IsAllowedToManage(svcName))
                    continue;

                bool isPrimary = DellServicePolicy.IsPrimaryConflictService(svcName);
                try
                {
                    using var sc = new ServiceController(svcName);
                    string display = sc.DisplayName;
                    ServiceStartMode startMode = sc.StartType;
                    ServiceControllerStatus status = sc.Status;

                    DellServiceState mappedState = status switch
                    {
                        ServiceControllerStatus.Running or ServiceControllerStatus.StartPending => DellServiceState.Running,
                        _ when startMode == ServiceStartMode.Disabled => DellServiceState.Disabled,
                        _ => DellServiceState.Stopped
                    };

                    if (isPrimary && mappedState == DellServiceState.Running)
                        anyConflictRunning = true;

                    list.Add(new DellServiceInfo(svcName, display, mappedState, startMode.ToString(), isPrimary));
                }
                catch (InvalidOperationException)
                {
                    list.Add(new DellServiceInfo(svcName, svcName, DellServiceState.NotInstalled, "Kurulu Değil", isPrimary));
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Servis durumu okunamadı: {Name}", svcName);
                    list.Add(new DellServiceInfo(svcName, svcName, DellServiceState.Unknown, "Bilinmiyor", isPrimary));
                }
            }

            string summary = anyConflictRunning
                ? "AWCC çakışması tespit edildi: DellTechHub / AWCCService aktif."
                : "Çakışan AWCC servisi çalışmıyor (Intel ipfsvc/dptftcs korundu).";

            return new DellServicesSnapshot(list, anyConflictRunning, summary);
        }
    }

    public (bool Success, string? Error, DellServicesSnapshot Snapshot) DisableConflictingServices()
    {
        lock (_lock)
        {
            var errors = new List<string>();

            foreach (string svcName in DellServicePolicy.ManagedDellServices)
            {
                if (!DellServicePolicy.IsAllowedToManage(svcName))
                    continue;

                try
                {
                    using var sc = new ServiceController(svcName);
                    _ = sc.Status; // throws InvalidOperationException if not installed

                    // 0. Guard against stopping any service that has a protected Intel dependent service
                    if (HasProtectedIntelDependent(sc, out string? protectedDep))
                    {
                        _logger.LogWarning("Korumalı Intel bağımlı servis ({Dep}) tespit edildi -> {Name} durdurulmadı.", protectedDep, svcName);
                        errors.Add($"{svcName}: korumalı Intel bağımlılığı ({protectedDep}) nedeniyle atlandı");
                        continue;
                    }

                    // 1. Set StartType = Disabled first so SCM will not respawn on crash/stop
                    if (!SetServiceStartType(svcName, ServiceDisabled))
                        errors.Add($"{svcName}: Disabled yapılamadı");

                    // 2. Stop running service
                    if (sc.Status != ServiceControllerStatus.Stopped && sc.Status != ServiceControllerStatus.StopPending)
                    {
                        sc.Stop();
                    }

                    try { sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(12)); }
                    catch { /* timeout non-fatal; subagents killed below */ }

                    _logger.LogInformation("Çakışan Dell servisi devre dışı bırakıldı: {Name}", svcName);
                }
                catch (InvalidOperationException)
                {
                    // Not installed -> skip cleanly
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Servis durdurma/devre dışı hatası: {Name}", svcName);
                    errors.Add($"{svcName}: {ex.Message}");
                }
            }

            // Clean up lingering AWCC 6.x sub-agents (NEVER touch Intel ipf_* processes)
            foreach (string procName in DellServicePolicy.ConflictingSubAgentProcesses)
            {
                if (DellServicePolicy.IsProtectedIntelService(procName))
                    continue;

                try
                {
                    foreach (var p in Process.GetProcessesByName(procName))
                    {
                        using (p)
                        {
                            p.Kill(entireProcessTree: false);
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "AWCC alt süreci kapatma uyarısı: {Proc}", procName);
                }
            }

            var snapshot = GetStatus();
            return (errors.Count == 0, errors.Count > 0 ? string.Join("; ", errors) : null, snapshot);
        }
    }

    public (bool Success, string? Error, DellServicesSnapshot Snapshot) RestoreServices()
    {
        lock (_lock)
        {
            var errors = new List<string>();

            foreach (string svcName in DellServicePolicy.ManagedDellServices)
            {
                if (!DellServicePolicy.IsAllowedToManage(svcName))
                    continue;

                try
                {
                    using var sc = new ServiceController(svcName);
                    _ = sc.Status;

                    uint targetStart = svcName.Equals("DellTechHub", StringComparison.OrdinalIgnoreCase)
                                       || svcName.Equals("DellClientManagementService", StringComparison.OrdinalIgnoreCase)
                        ? ServiceAutoStart
                        : ServiceDemandStart;

                    if (!SetServiceStartType(svcName, targetStart))
                        errors.Add($"{svcName}: başlangıç türü geri yüklenemedi");

                    if (sc.Status == ServiceControllerStatus.Stopped)
                    {
                        sc.Start();
                        try { sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(12)); }
                        catch { /* may take longer */ }
                    }

                    _logger.LogInformation("Dell servisi geri açıldı: {Name}", svcName);
                }
                catch (InvalidOperationException)
                {
                    // Not installed
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Servis geri yükleme hatası: {Name}", svcName);
                    errors.Add($"{svcName}: {ex.Message}");
                }
            }

            var snapshot = GetStatus();
            return (errors.Count == 0, errors.Count > 0 ? string.Join("; ", errors) : null, snapshot);
        }
    }

    private static bool HasProtectedIntelDependent(ServiceController sc, out string? protectedServiceName)
    {
        protectedServiceName = null;
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<ServiceController>();

        foreach (var dep in sc.DependentServices)
            queue.Enqueue(dep);

        while (queue.Count > 0)
        {
            using var current = queue.Dequeue();
            if (!visited.Add(current.ServiceName))
                continue;

            if (DellServicePolicy.IsProtectedIntelService(current.ServiceName))
            {
                protectedServiceName = current.ServiceName;
                while (queue.Count > 0) queue.Dequeue().Dispose();
                return true;
            }

            try
            {
                foreach (var nested in current.DependentServices)
                    queue.Enqueue(nested);
            }
            catch
            {
                // Non-fatal if nested dependency cannot be enumerated
            }
        }

        return false;
    }

    private static bool SetServiceStartType(string serviceName, uint startType)
    {
        if (!DellServicePolicy.IsAllowedToManage(serviceName))
            return false;

        IntPtr scm = NativeMethods.OpenSCManagerW(null, null, ScManagerConnect);
        if (scm == IntPtr.Zero) return false;

        try
        {
            IntPtr svc = NativeMethods.OpenServiceW(scm, serviceName, ServiceChangeConfig);
            if (svc == IntPtr.Zero) return false;

            try
            {
                return NativeMethods.ChangeServiceConfigW(
                    svc,
                    ServiceNoChange,
                    startType,
                    ServiceNoChange,
                    null, null, IntPtr.Zero, null, null, null, null);
            }
            finally
            {
                NativeMethods.CloseServiceHandle(svc);
            }
        }
        finally
        {
            NativeMethods.CloseServiceHandle(scm);
        }
    }

    private static class NativeMethods
    {
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr OpenSCManagerW(string? machineName, string? databaseName, uint desiredAccess);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr OpenServiceW(IntPtr scManager, string serviceName, uint desiredAccess);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool ChangeServiceConfigW(
            IntPtr service,
            uint serviceType,
            uint startType,
            uint errorControl,
            string? binaryPathName,
            string? loadOrderGroup,
            IntPtr tagId,
            string? dependencies,
            string? serviceStartName,
            string? password,
            string? displayName);

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool CloseServiceHandle(IntPtr handle);
    }
}
