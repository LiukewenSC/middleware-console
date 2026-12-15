@echo off
chcp 65001 >nul
title MiddlewareConsole - build all variants
cd /d "%~dp0"

echo ============================================
echo  MiddlewareConsole build (4 variants)
echo  Default: portable / portable-bundled / setup / setup-bundled
echo  Extra args are passed to scripts\build-all.ps1
echo  e.g. build-all.cmd -SkipBundledDownloads
echo ============================================
echo.

powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\build-all.ps1" %*

echo.
echo Exit code: %ERRORLEVEL%
echo.
echo Artifacts: %~dp0artifacts\build\
echo.
pause
