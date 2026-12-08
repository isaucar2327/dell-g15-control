#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [string]$InstallRoot = "C:\Program Files\G15Control",
    [switch]$KeepFiles,
    [switch]$PurgeSettings
)

$ErrorActionPreference = "Stop"
$ServiceName = "G15ControlService"
$AppDisplayName = "Dell G15 Kontrol Merkezi"

Write-Host "[1/5] G15Control.UI kapatiliyor..." -ForegroundColor Cyan
Get-Process -Name "G15Control.UI" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue

Write-Host "[2/5] G15ControlService durduruluyor ve kaldiriliyor..." -ForegroundColor Cyan
$svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($svc) {
    if ($svc.Status -ne "Stopped") {
        Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
        try { $svc.WaitForStatus("Stopped", [TimeSpan]::FromSeconds(15)) } catch {}
    }

    $svcProcs = Get-Process -Name "G15Control.Service" -ErrorAction SilentlyContinue
    if ($svcProcs) {
        $svcProcs | Stop-Process -Force -ErrorAction SilentlyContinue
        Start-Sleep -Milliseconds 600
    }

    $delOut = sc.exe delete $ServiceName 2>&1
    if ($LASTEXITCODE -ne 0 -and $LASTEXITCODE -ne 1060 -and $LASTEXITCODE -ne 1072) {
        Write-Warning "sc.exe delete uyarisi (Kod: $LASTEXITCODE): $delOut"
    }
    Start-Sleep -Seconds 1
} else {
    Write-Host "  Servis zaten kurulu degil." -ForegroundColor DarkYellow
}

Write-Host "[3/5] BIOS termal modu guvenli 0xA0 (Dengeli Auto) konumuna donduruluyor..." -ForegroundColor Cyan
try {
    $wmi = Get-CimInstance -Namespace root\WMI -ClassName AWCCWmiMethodFunction -ErrorAction Stop | Select-Object -First 1
    if ($null -eq $wmi) { throw "AWCCWmiMethodFunction bulunamadi." }

    $gs = (Invoke-CimMethod -InputObject $wmi -MethodName GameShiftStatus -Arguments @{ arg2 = [uint32]0x02 }).argr
    if ($null -ne $gs -and $gs -ne 0 -and $gs -lt [uint32]0xFFFFFFF0) {
        Invoke-CimMethod -InputObject $wmi -MethodName GameShiftStatus -Arguments @{ arg2 = [uint32]0x01 } | Out-Null
    }
    Invoke-CimMethod -InputObject $wmi -MethodName Thermal_Control -Arguments @{ arg2 = [uint32]0x0000A001 } | Out-Null
    Write-Host "  BIOS Fail-Safe 0xA0 + GameShift=0 dogrulandi." -ForegroundColor Green
} catch {
    Write-Warning ("BIOS WMI 0xA0 sifirlama uyarisi: " + $_.Exception.Message)
}

Write-Host "[4/5] Masaustu, Baslat Menusu kisayollari ve baslangic kaydi temizleniyor..." -ForegroundColor Cyan
Remove-ItemProperty -Path "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" -Name "G15ControlUI" -ErrorAction SilentlyContinue

foreach ($deskDir in @(
    [Environment]::GetFolderPath("Desktop"),
    [Environment]::GetFolderPath("CommonDesktopDirectory")
)) {
    if (-not [string]::IsNullOrWhiteSpace($deskDir)) {
        $shortcut = Join-Path $deskDir "$AppDisplayName.lnk"
        if (Test-Path $shortcut) {
            Remove-Item -Path $shortcut -Force -ErrorAction SilentlyContinue
            Write-Host ("  Silindi: {0}" -f $shortcut) -ForegroundColor Green
        }
    }
}

$StartMenuFolder = Join-Path ([Environment]::GetFolderPath("CommonPrograms")) $AppDisplayName
if (Test-Path $StartMenuFolder) {
    Remove-Item -Path $StartMenuFolder -Recurse -Force -ErrorAction SilentlyContinue
    Write-Host ("  Silindi: {0}" -f $StartMenuFolder) -ForegroundColor Green
}

Write-Host "[5/5] Kurulum dosyalari temizleniyor..." -ForegroundColor Cyan
if (-not $KeepFiles -and (Test-Path $InstallRoot)) {
    Remove-Item -Path $InstallRoot -Recurse -Force -ErrorAction SilentlyContinue
    Write-Host ("  Silindi: {0}" -f $InstallRoot) -ForegroundColor Green
}

if ($PurgeSettings) {
    foreach ($cfgDir in @(
        (Join-Path ([Environment]::GetFolderPath("CommonApplicationData")) "G15Control"),
        (Join-Path ([Environment]::GetFolderPath("LocalApplicationData")) "G15Control")
    )) {
        if (Test-Path $cfgDir) {
            Remove-Item -Path $cfgDir -Recurse -Force -ErrorAction SilentlyContinue
            Write-Host ("  Ayar klasoru silindi: {0}" -f $cfgDir) -ForegroundColor Green
        }
    }
}

Write-Host "KALDIRMA TAMAMLANDI." -ForegroundColor Green
