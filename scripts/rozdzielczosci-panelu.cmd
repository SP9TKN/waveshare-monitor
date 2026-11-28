@echo off
rem Dodaje rozdzielczosci panelu (800x448, 1024x576, 640x360) do sterownika ekranu wirtualnego Parsec.
rem Prosi o uprawnienia administratora.
net session >nul 2>&1 || (powershell.exe -NoProfile -Command "Start-Process -FilePath '%~f0' -Verb RunAs" & exit /b)
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0rozdzielczosci-panelu.ps1" %*
set KOD=%ERRORLEVEL%
echo.
pause
exit /b %KOD%
