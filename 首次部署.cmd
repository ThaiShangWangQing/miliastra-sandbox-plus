@echo off
setlocal DisableDelayedExpansion
chcp 65001 >nul
set "PSModulePath=%SystemRoot%\System32\WindowsPowerShell\v1.0\Modules"
pushd "%~dp0." || exit /b 5
call .\check-scripts.cmd
set "rc=%errorlevel%"
popd
if not "%rc%"=="0" goto done
set "build="
if exist "%~dp0release.json" set "build=-SkipBuild"
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoLogo -NoProfile -ExecutionPolicy RemoteSigned -File "%~dp0部署.ps1" %build% -Verify %*
set "rc=%errorlevel%"
if "%rc%"=="0" echo 部署完成，可双击“启动编辑器.cmd”或“启动在线编辑器.cmd”。
:done
if "%~1"=="" pause
exit /b %rc%
