@echo off
rem Reguly zapory dla WS Monitor Serwer (prosi o uprawnienia administratora).
net session >nul 2>&1 || (powershell.exe -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs" & exit /b)
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0open-firewall.ps1" %*
set KOD=%ERRORLEVEL%
echo.
pause
exit /b %KOD%
