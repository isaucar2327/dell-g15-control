#Requires -RunAsAdministrator
[CmdletBinding()]
param()

$ErrorActionPreference = "Stop"

# Strictly mirrors DellServicePolicy.ManagedDellServices.
# Protected Intel thermal services (ipfsvc, ipf_uf, ipf_helper, dptftcs) are NEVER touched.
$ManagedDellServices = @("DellTechHub", "AWCCService", "DellClientManagementService")
$ProtectedIntelServices = @("ipfsvc", "ipf_uf", "ipf_helper", "dptftcs")

Write-Host "[1/3] Cakisan Dell/AWCC servisleri devre disi birakilip durduruluyor..." -ForegroundColor Cyan
foreach ($svcName in $ManagedDellServices) {
    if ($ProtectedIntelServices -contains $svcName) { continue }

    $svc = Get-Service -Name $svcName -ErrorAction SilentlyContinue
    if (-not $svc) {
        Write-Host ("  {0} kurulu degil (atlandi)." -f $svcName) -ForegroundColor DarkYellow
        continue
    }

    $protectedDep = $svc.DependentServices | Where-Object { $ProtectedIntelServices -contains $_.Name } | Select-Object -First 1
    if ($protectedDep) {
        Write-Warning ("  {0} korumali Intel servisine ({1}) bagli; atlandi." -f $svcName, $protectedDep.Name)
        continue
    }

    Set-Service -Name $svcName -StartupType Disabled
    if ($svc.Status -ne "Stopped") {
        Stop-Service -Name $svcName -Force -ErrorAction SilentlyContinue
        try { $svc.WaitForStatus("Stopped", [TimeSpan]::FromSeconds(15)) } catch {}
    }
    Write-Host ("  {0} -> Status={1}, StartType=Disabled" -f $svcName, (Get-Service -Name $svcName).Status) -ForegroundColor Green
}

Write-Host "[2/3] Kalan AWCC 6.x alt surecleri kapatiliyor..." -ForegroundColor Cyan
$awccAgents = @(
    "AWPerformance.SCSubAgent",
    "AWPerformance.UCSubAgent",
    "AWCC.SCSubAgent",
    "AWCC.UCSubAgent",
    "AlienFXSubAgent"
)
foreach ($procName in $awccAgents) {
    if ($ProtectedIntelServices -contains $procName) { continue }
    Get-Process -Name $procName -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
}

Write-Host "[3/3] Intel termal servislerinin (ipfsvc, ipf_uf, ipf_helper, dptftcs) korundugu dogrulaniyor..." -ForegroundColor Cyan
Get-Service -Name $ProtectedIntelServices -ErrorAction SilentlyContinue | Format-Table Name, Status, StartType -AutoSize

Write-Host "AWCC cakisma korumasi etkin. Geri almak icin: scripts\restore-awcc.ps1" -ForegroundColor Green
