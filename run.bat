@echo off
chcp 65001 >nul 2>&1
title OpenERP launcher
rem Usage: run.bat [start|restart|stop|status] [-Mode auto|wsl|native] [-NoBrowser]
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0run.ps1" %*
if errorlevel 1 pause
exit /b %errorlevel%
