@echo off
chcp 65001 >nul
call "%~dp0db.bat" start all
if "%~1"=="" pause >nul
