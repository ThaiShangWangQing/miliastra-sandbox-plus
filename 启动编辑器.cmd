@echo off
setlocal
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File "%~dp0start.ps1" %*
set "sandbox_rc=%errorlevel%"
if not "%sandbox_rc%"=="0" pause
exit /b %sandbox_rc%
