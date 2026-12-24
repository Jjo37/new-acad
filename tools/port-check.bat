@echo off
title Hank port check
cd /d %~dp0..
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0port-check.ps1"
echo.
pause
