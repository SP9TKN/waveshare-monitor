@echo off
rem Wlacza watchdoga: WS Monitor Serwer startuje sam po zalogowaniu i wraca, gdy padnie.
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0start-ws-watchdog.ps1" %*
set KOD=%ERRORLEVEL%
echo.
pause
exit /b %KOD%
