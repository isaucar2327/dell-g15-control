@echo off
setlocal
chcp 65001 >nul
title Dell G15 Kontrol Merkezi - Kaldirma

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
echo   Dell G15 5530 Kontrol Merkezi - Kaldirma
echo ============================================================
echo.

powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\uninstall-service.ps1"
set "RC=%errorlevel%"

echo.
if not "%RC%"=="0" (
    echo [HATA] Kaldirma sirasinda sorun olustu ^(Kod: %RC%^).
    echo.
    pause
    exit /b %RC%
)

echo [BASARILI] G15Control kaldirildi ve BIOS termal modu guvenli 0xA0 ^(Dengeli Auto^) konumuna donduruldu.
echo.
pause
exit /b 0
