@echo off
setlocal
chcp 65001 >nul
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File "%~dp0升级在线版.ps1" %*
set "rc=%errorlevel%"
if "%~1"=="" pause
exit /b %rc%
