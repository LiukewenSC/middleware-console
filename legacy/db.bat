@echo off
chcp 65001 >nul
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0db.ps1" %*
if "%~1"=="" pause >nul
