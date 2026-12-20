@echo off
setlocal DisableDelayedExpansion
chcp 65001 >nul
set "PSModulePath=%SystemRoot%\System32\WindowsPowerShell\v1.0\Modules"
pushd "%~dp0." || exit /b 5
call .\check-scripts.cmd
set "rc=%errorlevel%"
popd
if not "%rc%"=="0" goto done
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoLogo -NoProfile -ExecutionPolicy RemoteSigned -File "%~dp0start.ps1" %*
set "rc=%errorlevel%"
:done
if not "%rc%"=="0" if "%~1"=="" pause
exit /b %rc%
