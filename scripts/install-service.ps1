#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [string]$InstallRoot = "C:\Program Files\G15Control",
    [switch]$RegisterStartup,
    [switch]$NoLaunchUI
)

$ErrorActionPreference = "Stop"
$ServiceName = "G15ControlService"
$AppDisplayName = "Dell G15 Kontrol Merkezi"
$RepoRoot = Split-Path -Parent $PSScriptRoot

$PayloadServiceDir = Join-Path $RepoRoot "payload\Service"
$PayloadUiDir = Join-Path $RepoRoot "payload\UI"
$PayloadServiceExe = Join-Path $PayloadServiceDir "G15Control.Service.exe"
$PayloadUiExe = Join-Path $PayloadUiDir "G15Control.UI.exe"

$ServiceProj = Join-Path $RepoRoot "src\G15Control.Service\G15Control.Service.csproj"
$UiProj = Join-Path $RepoRoot "src\G15Control.UI\G15Control.UI.csproj"

$ServiceDest = Join-Path $InstallRoot "Service"
$UiDest = Join-Path $InstallRoot "UI"

$IsPayloadMode = (Test-Path $PayloadServiceExe) -and (Test-Path $PayloadUiExe)

Write-Host "[1/6] Acik arayuz ve mevcut servis kapatiliyor..." -ForegroundColor Cyan
$uiProcs = Get-Process -Name "G15Control.UI" -ErrorAction SilentlyContinue
if ($uiProcs) {
    $uiProcs | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 800
}

$existing = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($existing) {
    if ($existing.Status -ne "Stopped") {
        Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
        try { $existing.WaitForStatus("Stopped", [TimeSpan]::FromSeconds(15)) } catch {}
    }

    # Fallback: force-kill hung service binary so files are never locked
    $svcProcs = Get-Process -Name "G15Control.Service" -ErrorAction SilentlyContinue
    if ($svcProcs) {
        $svcProcs | Stop-Process -Force -ErrorAction SilentlyContinue
        Start-Sleep -Milliseconds 800
    }

    $delOut = sc.exe delete $ServiceName 2>&1
    if ($LASTEXITCODE -ne 0 -and $LASTEXITCODE -ne 1060 -and $LASTEXITCODE -ne 1072) {
        throw "sc.exe delete basarisiz (Kod: $LASTEXITCODE): $delOut"
    }

    # Wait until SCM fully removes the service entry (prevents ERROR_SERVICE_MARKED_FOR_DELETE 1072)
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    while ([DateTime]::UtcNow -lt $deadline) {
        if (-not (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue)) { break }
        Start-Sleep -Milliseconds 400
    }
    if (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue) {
        throw "Mevcut $ServiceName SCM tarafindan silinmeyi bekliyor (1072). Lutfen Hizmetler (services.msc) penceresini kapatip tekrar deneyin."
    }
}

foreach ($dir in @($ServiceDest, $UiDest)) {
    if (Test-Path $dir) {
        try {
            Remove-Item -Path $dir -Recurse -Force -ErrorAction Stop
        } catch {
            Start-Sleep -Seconds 1
            Remove-Item -Path $dir -Recurse -Force -ErrorAction Stop
        }
    }
    New-Item -ItemType Directory -Path $dir -Force | Out-Null
}

if ($IsPayloadMode) {
    Write-Host "[2/6] Hazir paket modu algilandi (.NET kurulumu gerekmez) -> dosyalar kopyalaniyor..." -ForegroundColor Cyan
    Copy-Item -Path (Join-Path $PayloadServiceDir "*") -Destination $ServiceDest -Recurse -Force
    Copy-Item -Path (Join-Path $PayloadUiDir "*") -Destination $UiDest -Recurse -Force
} else {
    Write-Host "[2/6] Kaynak kod modu algilandi -> Release derleme ve publish (Service + UI)..." -ForegroundColor Cyan
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
        throw "dotnet SDK bulunamadi ve hazir payload klasoru yok. Lutfen GitHub Release ZIP paketini kullanin veya .NET 8 SDK kurun."
    }
    dotnet publish $ServiceProj -c Release -r win-x64 --no-self-contained -o $ServiceDest
    if ($LASTEXITCODE -ne 0) { throw "G15Control.Service publish basarisiz." }

    dotnet publish $UiProj -c Release -r win-x64 --no-self-contained -o $UiDest
    if ($LASTEXITCODE -ne 0) { throw "G15Control.UI publish basarisiz." }
}

$ServiceExe = Join-Path $ServiceDest "G15Control.Service.exe"
$UiExe = Join-Path $UiDest "G15Control.UI.exe"
if (-not (Test-Path $ServiceExe)) { throw "Servis exe bulunamadi: $ServiceExe" }
if (-not (Test-Path $UiExe)) { throw "UI exe bulunamadi: $UiExe" }

Write-Host "[3/6] Windows Servisi (LocalSystem, Automatic, depend=Winmgmt) olusturuluyor..." -ForegroundColor Cyan
$createOut = sc.exe create $ServiceName binPath= "`"$ServiceExe`"" start= auto depend= Winmgmt obj= LocalSystem DisplayName= "Dell G15 Control Service" 2>&1
if ($LASTEXITCODE -ne 0) { throw "sc.exe create basarisiz (Kod: $LASTEXITCODE): $createOut" }

$descOut = sc.exe description $ServiceName "Dell G15 5530 AWCC WMI, NVML ve PowrProf kontrol servisi (WinRing0 yok, zorunlu sicaklik fail-safe)." 2>&1
if ($LASTEXITCODE -ne 0) { Write-Warning "sc.exe description uyarisi: $descOut" }

Write-Host "[4/6] Otomatik kurtarma (sc failure) yapilandiriliyor..." -ForegroundColor Cyan
$failOut = sc.exe failure $ServiceName reset= 86400 actions= restart/2000/restart/5000/restart/10000 2>&1
if ($LASTEXITCODE -ne 0) { Write-Warning "sc.exe failure uyarisi: $failOut" }
$flagOut = sc.exe failureflag $ServiceName 1 2>&1
if ($LASTEXITCODE -ne 0) { Write-Warning "sc.exe failureflag uyarisi: $flagOut" }

Write-Host "[5/6] Masaustu ve Baslat Menusu kisayollari olusturuluyor..." -ForegroundColor Cyan
$wsh = New-Object -ComObject WScript.Shell

# Use Public Desktop so both Admin and Standard-User UAC accounts see the shortcut reliably
$DesktopDir = [Environment]::GetFolderPath("CommonDesktopDirectory")
if ([string]::IsNullOrWhiteSpace($DesktopDir)) { $DesktopDir = [Environment]::GetFolderPath("Desktop") }
$DesktopShortcutPath = Join-Path $DesktopDir "$AppDisplayName.lnk"
$scDesk = $wsh.CreateShortcut($DesktopShortcutPath)
$scDesk.TargetPath = $UiExe
$scDesk.WorkingDirectory = $UiDest
$scDesk.IconLocation = "$UiExe,0"
$scDesk.Description = "Dell G15 5530 Fan, Termal Profil ve RTX 4050 Kontrol Merkezi"
$scDesk.Save()

$StartMenuFolder = Join-Path ([Environment]::GetFolderPath("CommonPrograms")) $AppDisplayName
New-Item -ItemType Directory -Path $StartMenuFolder -Force | Out-Null
$StartMenuShortcutPath = Join-Path $StartMenuFolder "$AppDisplayName.lnk"
$scStart = $wsh.CreateShortcut($StartMenuShortcutPath)
$scStart.TargetPath = $UiExe
$scStart.WorkingDirectory = $UiDest
$scStart.IconLocation = "$UiExe,0"
$scStart.Description = "Dell G15 5530 Fan, Termal Profil ve RTX 4050 Kontrol Merkezi"
$scStart.Save()

if ($RegisterStartup) {
    Set-ItemProperty -Path "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" -Name "G15ControlUI" -Value "`"$UiExe`" --minimized"
    Write-Host "  Windows acilisinda tepside baslatma (HKCU Run) kaydedildi." -ForegroundColor Green
}

Write-Host "[6/6] Servis baslatiliyor..." -ForegroundColor Cyan
Start-Service -Name $ServiceName
Start-Sleep -Seconds 2
$svc = Get-Service -Name $ServiceName
Write-Host ("TAMAMLANDI: {0} -> Status={1}, StartType={2}" -f $svc.Name, $svc.Status, $svc.StartType) -ForegroundColor Green
Write-Host ("Masaustu Kisayolu  : {0}" -f $DesktopShortcutPath) -ForegroundColor Yellow
Write-Host ("Baslat Menusu      : {0}" -f $StartMenuShortcutPath) -ForegroundColor Yellow
Write-Host ("UI Calistirilabilir: {0}" -f $UiExe) -ForegroundColor Yellow

if (-not $NoLaunchUI) {
    Write-Host "Arayuz standart kullanici oturumunda baslatiliyor..." -ForegroundColor Cyan
    Start-Process -FilePath "explorer.exe" -ArgumentList "`"$UiExe`""
}
