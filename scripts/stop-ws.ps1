# Stops the Waveshare Monitor server. The panel keeps its last picture and reconnects by itself
# once a server is started again (start-ws.ps1). Touches held down in Windows are released by the
# server when its session ends; a killed server cannot, so Windows cancels them itself.
#
# While the watchdog is on it starts the server again within ~30 s - run stop-ws-watchdog.ps1
# first to keep it stopped. Also run this before rebuilding: Windows will not overwrite a
# running ws-monitor-serwer.exe.

. "$PSScriptRoot\ws-common.ps1"

$servers = @(Get-WsServer)
if ($servers.Count -eq 0) {
    Write-Host 'WS Monitor Serwer nie byl uruchomiony.'
} else {
    foreach ($p in $servers) {
        Stop-Process -Id $p.Id -Force
        [void](Wait-Process -Id $p.Id -Timeout 5 -ErrorAction SilentlyContinue)
        Write-Host "Zatrzymano WS Monitor Serwer (PID $($p.Id))."
    }
}

if (Get-ScheduledTask -TaskName $wsTask -ErrorAction SilentlyContinue) {
    Write-Host ''
    Write-Host 'UWAGA: watchdog WS Monitor Serwer jest wlaczony - uruchomi serwer ponownie w ciagu ok. 30 s.' -ForegroundColor Yellow
    Write-Host 'Zeby zatrzymac na stale, najpierw uruchom stop-ws-watchdog.'                         -ForegroundColor Yellow
}
exit 0
