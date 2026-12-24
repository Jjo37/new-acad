@echo off
title Hank port config
cd /d %~dp0..
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0port-config.ps1"
