@echo off
setlocal EnableExtensions
rem P2PRemote one-click diagnostics export (masked config/logs/network/ports/connectivity -> zip).
rem Usage:
rem   Export-P2PDiagnostics.cmd                        output to Desktop
rem   Export-P2PDiagnostics.cmd -OutputDirectory C:\tmp
rem   Export-P2PDiagnostics.cmd -OutputPath C:\tmp\diag.zip -NoPause
rem Non-admin OK; firewall / UDP endpoint items are marked requires_admin in the report.
set "SCRIPT=%~dp0Export-P2PDiagnostics.ps1"
if not exist "%SCRIPT%" (
  echo [ERROR] Script not found: "%SCRIPT%"
  set "P2P_DIAG_EXIT=1"
  goto Done
)
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%SCRIPT%" %*
set "P2P_DIAG_EXIT=%ERRORLEVEL%"
:Done
if "%P2P_DIAG_EXIT%"=="0" (
  echo.
  echo [OK] Export finished. Send the ZIP shown above to the developer; run once on each side.
) else (
  echo.
  echo [ERROR] Export failed, exit code %P2P_DIAG_EXIT%.
)
echo %* | findstr /I "NoPause" >nul
if errorlevel 1 (
  echo.
  pause
)
exit /b %P2P_DIAG_EXIT%
