@echo off
rem Wylacza watchdoga WS Monitor Serwer (sam serwer zostaje).
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0stop-ws-watchdog.ps1" %*
set KOD=%ERRORLEVEL%
echo.
pause
exit /b %KOD%
