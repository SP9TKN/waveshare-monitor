# Starts the Waveshare Monitor server now, hidden and independent of this window. Does nothing
# when it is already running. Stop it with stop-ws.ps1; autostart after a Windows restart with
# start-ws-watchdog.ps1.

. "$PSScriptRoot\ws-common.ps1"

if (-not (Test-Path $wsExe)) {
    Write-Error "Brak $wsExe`nZbuduj serwer: dotnet build server\ws-monitor-serwer -c Release"
    exit 1
}

$running = Get-WsServer
if ($running) {
    Write-Host "WS Monitor Serwer juz dziala (PID $($running.Id))."
    exit 0
}

$id = Start-WsServer
if (-not $id) {
    Write-Error 'Nie udalo sie uruchomic serwera (Win32_Process.Create).'
    exit 1
}

# A server that cannot bind its port (or lacks the .NET runtime) exits within a moment.
Start-Sleep -Seconds 3
if (-not (Get-Process -Id $id -ErrorAction SilentlyContinue)) {
    Write-Error "Serwer zakonczyl sie zaraz po starcie - zajrzyj do $wsLogDir\log.txt"
    exit 1
}
Write-Host "WS Monitor Serwer uruchomiony (PID $id). Panel polaczy sie sam. Log: $wsLogDir\log.txt"

if (Get-ScheduledTask -TaskName $wsTask -ErrorAction SilentlyContinue) {
    Write-Host "Watchdog WS Monitor Serwer jest wlaczony - bedzie pilnowal serwera."
}
exit 0
