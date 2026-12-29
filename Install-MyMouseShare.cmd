@echo off
setlocal
set "PSModulePath=%SystemRoot%\System32\WindowsPowerShell\v1.0\Modules"
pushd "%TEMP%" || exit /b 1
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -STA -ExecutionPolicy Bypass -File "%~dp0Install-MyMouseShare.ps1" %*
set "installExit=%errorlevel%"
if not "%installExit%"=="0" pause
popd
exit /b %installExit%
