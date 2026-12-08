namespace G15Control.Core.Constants;

/// <summary>
/// Strict allowlist/denylist policy for Dell/AWCC conflict management.
/// Intel thermal services (ipfsvc, ipf_uf, ipf_helper, dptftcs) are ALWAYS protected.
/// </summary>
public static class DellServicePolicy
{
    public static readonly string[] ManagedDellServices =
    [
        "DellTechHub",
        "AWCCService",
        "DellClientManagementService"
    ];

    public static readonly string[] PrimaryConflictServices =
    [
        "DellTechHub",
        "AWCCService"
    ];

    public static readonly string[] ConflictingSubAgentProcesses =
    [
        "AWPerformance.SCSubAgent",
        "AWPerformance.UCSubAgent",
        "AWCC.SCSubAgent",
        "AWCC.UCSubAgent",
        "AlienFXSubAgent"
    ];

    public static readonly string[] ProtectedIntelServices =
    [
        "ipfsvc",
        "ipf_uf",
        "ipf_helper",
        "dptftcs"
    ];

    public static bool IsProtectedIntelService(string serviceName)
    {
        if (string.IsNullOrWhiteSpace(serviceName)) return false;
        return ProtectedIntelServices.Any(p => p.Equals(serviceName.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsAllowedToManage(string serviceName)
    {
        if (string.IsNullOrWhiteSpace(serviceName)) return false;
        if (IsProtectedIntelService(serviceName)) return false;
        return ManagedDellServices.Any(m => m.Equals(serviceName.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsPrimaryConflictService(string serviceName)
    {
        if (string.IsNullOrWhiteSpace(serviceName)) return false;
        return PrimaryConflictServices.Any(p => p.Equals(serviceName.Trim(), StringComparison.OrdinalIgnoreCase));
    }
}
