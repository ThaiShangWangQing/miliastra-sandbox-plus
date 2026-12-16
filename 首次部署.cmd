@echo off
setlocal
chcp 65001 >nul
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File "%~dp0部署.ps1" -SkipBuild -Verify %*
set "rc=%errorlevel%"
if "%rc%"=="0" echo 现在可以双击“启动编辑器.cmd”。
if "%~1"=="" pause
exit /b %rc%
