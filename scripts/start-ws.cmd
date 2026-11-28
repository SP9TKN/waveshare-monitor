@echo off
rem Uruchamia WS Monitor Serwer teraz - ukryty, niezalezny od tego okna. Zatrzymanie: stop-ws.cmd.
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0start-ws.ps1" %*
set KOD=%ERRORLEVEL%
echo.
pause
exit /b %KOD%
