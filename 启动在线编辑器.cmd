@echo off
setlocal
chcp 65001 >nul
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File "%~dp0启动在线编辑器.ps1" %*
set "rc=%errorlevel%"
if "%~1"=="" pause
exit /b %rc%
