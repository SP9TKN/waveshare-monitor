@echo off
rem Zatrzymuje WS Monitor Serwer (przy wlaczonym watchdogu wroci za ok. 30 s).
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0stop-ws.ps1" %*
set KOD=%ERRORLEVEL%
echo.
pause
exit /b %KOD%
