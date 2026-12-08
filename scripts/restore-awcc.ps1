#Requires -RunAsAdministrator
[CmdletBinding()]
param()

$ErrorActionPreference = "Stop"

# Strictly mirrors DellServicePolicy.ManagedDellServices.
$ManagedDellServices = @(
    @{ Name = "DellTechHub"; StartType = "Automatic" },
    @{ Name = "AWCCService"; StartType = "Manual" },
    @{ Name = "DellClientManagementService"; StartType = "Automatic" }
)
$ProtectedIntelServices = @("ipfsvc", "ipf_uf", "ipf_helper", "dptftcs")

Write-Host "[1/2] Dell/AWCC servisleri geri yuklenip baslatiliyor..." -ForegroundColor Cyan
foreach ($entry in $ManagedDellServices) {
    $svcName = $entry.Name
    $startType = $entry.StartType
    if ($ProtectedIntelServices -contains $svcName) { continue }

    $svc = Get-Service -Name $svcName -ErrorAction SilentlyContinue
    if (-not $svc) {
        Write-Host ("  {0} kurulu degil (atlandi)." -f $svcName) -ForegroundColor DarkYellow
        continue
    }

    Set-Service -Name $svcName -StartupType $startType
    if ($svc.Status -ne "Running") {
        Start-Service -Name $svcName -ErrorAction SilentlyContinue
        try { $svc.WaitForStatus("Running", [TimeSpan]::FromSeconds(15)) } catch {}
    }
    Write-Host ("  {0} -> Status={1}, StartType={2}" -f $svcName, (Get-Service -Name $svcName).Status, $startType) -ForegroundColor Green
}

Write-Host "[2/2] Servis durum ozeti (korumali Intel servisleri dahil):" -ForegroundColor Cyan
Get-Service -Name (@("DellTechHub", "AWCCService", "DellClientManagementService") + $ProtectedIntelServices) -ErrorAction SilentlyContinue | Format-Table Name, Status, StartType -AutoSize
