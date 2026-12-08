[CmdletBinding()]
param(
    [string]$Version = "v1.0"
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$SlnPath = Join-Path $RepoRoot "G15Control.sln"
$DistDir = Join-Path $RepoRoot "dist"
$StageDir = Join-Path $DistDir "staging-$Version"
$ZipName = "G15Control-$Version-win-x64.zip"
$ZipPath = Join-Path $DistDir $ZipName

$ServiceProj = Join-Path $RepoRoot "src\G15Control.Service\G15Control.Service.csproj"
$UiProj = Join-Path $RepoRoot "src\G15Control.UI\G15Control.UI.csproj"

$StagePayloadService = Join-Path $StageDir "payload\Service"
$StagePayloadUi = Join-Path $StageDir "payload\UI"
$StageScripts = Join-Path $StageDir "scripts"

Write-Host "[1/6] Staging ve onceki Release derleme artigi temizleniyor..." -ForegroundColor Cyan
if (Test-Path $StageDir) { Remove-Item -Path $StageDir -Recurse -Force }
if (Test-Path $ZipPath) { Remove-Item -Path $ZipPath -Force }
New-Item -ItemType Directory -Path $StagePayloadService -Force | Out-Null
New-Item -ItemType Directory -Path $StagePayloadUi -Force | Out-Null
New-Item -ItemType Directory -Path $StageScripts -Force | Out-Null

dotnet clean $SlnPath -c Release -v quiet
if ($LASTEXITCODE -ne 0) { throw "dotnet clean -c Release basarisiz." }

$commonPublishProps = @(
    "-c", "Release",
    "-r", "win-x64",
    "--self-contained", "true",
    "-p:DebugType=none",
    "-p:DebugSymbols=false",
    "-p:ContinuousIntegrationBuild=true",
    "-p:Deterministic=true",
    "-p:SatelliteResourceLanguages=tr%3Ben"
)

Write-Host "[2/6] G15Control.Service (win-x64, self-contained, Release, temiz yollar) yayinlaniyor..." -ForegroundColor Cyan
dotnet publish $ServiceProj @commonPublishProps -o $StagePayloadService
if ($LASTEXITCODE -ne 0) { throw "G15Control.Service self-contained publish basarisiz." }

Write-Host "[3/6] G15Control.UI (win-x64, self-contained, Release, temiz yollar) yayinlaniyor..." -ForegroundColor Cyan
dotnet publish $UiProj @commonPublishProps -o $StagePayloadUi
if ($LASTEXITCODE -ne 0) { throw "G15Control.UI self-contained publish basarisiz." }

Write-Host "[4/6] Gereksiz createdump.exe / .pdb dosyalari temizleniyor..." -ForegroundColor Cyan
foreach ($dir in @($StagePayloadService, $StagePayloadUi)) {
    Get-ChildItem -Path $dir -Recurse -Include "createdump.exe", "*.pdb" -ErrorAction SilentlyContinue |
        Remove-Item -Force -ErrorAction SilentlyContinue
}

Write-Host "[5/6] Baslaticilar, yonetim betikleri ve README kopyalaniyor..." -ForegroundColor Cyan
Copy-Item -Path (Join-Path $RepoRoot "Kur-Guncelle.bat") -Destination $StageDir -Force
Copy-Item -Path (Join-Path $RepoRoot "Kaldir.bat") -Destination $StageDir -Force
Copy-Item -Path (Join-Path $RepoRoot "README.md") -Destination $StageDir -Force

$scriptsToCopy = @(
    "install-service.ps1",
    "uninstall-service.ps1",
    "pause-awcc.ps1",
    "restore-awcc.ps1"
)
foreach ($s in $scriptsToCopy) {
    $src = Join-Path $RepoRoot "scripts\$s"
    if (Test-Path $src) {
        Copy-Item -Path $src -Destination $StageScripts -Force
    }
}

Write-Host "[6/6] Release ZIP olusturuluyor: $ZipPath" -ForegroundColor Cyan
Compress-Archive -Path (Join-Path $StageDir "*") -DestinationPath $ZipPath -CompressionLevel Optimal -Force

Remove-Item -Path $StageDir -Recurse -Force -ErrorAction SilentlyContinue

$zipItem = Get-Item $ZipPath
$sizeMb = [math]::Round($zipItem.Length / 1MB, 2)
Write-Host ("TAMAMLANDI: {0} ({1} MB / {2} byte)" -f $zipItem.FullName, $sizeMb, $zipItem.Length) -ForegroundColor Green
