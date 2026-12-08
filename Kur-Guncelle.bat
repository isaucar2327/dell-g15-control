@echo off
setlocal
chcp 65001 >nul
title Dell G15 Kontrol Merkezi - Kurulum / Guncelleme

:: Yonetici yetkisi yoksa UAC ile otomatik yukselt
net session >nul 2>&1
if %errorlevel% neq 0 (
    echo Yonetici izni isteniyor ^(UAC^)...
    set "SELF=%~f0"
    powershell -NoProfile -ExecutionPolicy Bypass -Command "Start-Process -FilePath $env:SELF -Verb RunAs"
    exit /b %errorlevel%
)

cd /d "%~dp0"
echo ============================================================
echo   Dell G15 5530 Kontrol Merkezi - Kurulum / Guncelleme
echo ============================================================
echo.

powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\install-service.ps1" -RegisterStartup
set "RC=%errorlevel%"

echo.
if not "%RC%"=="0" (
    echo [HATA] Kurulum basarisiz oldu ^(Kod: %RC%^). Yukaridaki hata mesajini inceleyin.
    echo.
    pause
    exit /b %RC%
)

echo [BASARILI] Kurulum tamamlandi! Arayuz baslatildi ve Masaustu/Baslat kisayollari olusturuldu.
echo.
pause
exit /b 0
