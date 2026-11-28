# Turns the Waveshare watchdog off for good: removes the "WS-Monitor-Serwer-Watchdog" scheduled task and
# kills every running copy. The server itself is NOT touched - stop it with stop-ws.ps1.

. "$PSScriptRoot\ws-common.ps1"

$taskName = $wsTask

function Get-WatchdogProcesses {
    Get-CimInstance Win32_Process -Filter "Name='powershell.exe' OR Name='pwsh.exe'" -ErrorAction SilentlyContinue |
        Where-Object { $_.CommandLine -match '[\\"]ws-watchdog\.ps1' }
}

$failed = $false

if (Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue) {
    try {
        Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction Stop
        Write-Host "Zadanie '$taskName' usuniete - watchdog nie wroci przy logowaniu."
    } catch {
        Write-Error "Nie udalo sie usunac zadania '$taskName': $($_.Exception.Message)`nUruchom stop-ws-watchdog jako administrator."
        $failed = $true
    }
} else {
    Write-Host "Zadania '$taskName' nie ma - nic do usuniecia."
}

$sw = [Diagnostics.Stopwatch]::StartNew()
while ($sw.Elapsed.TotalSeconds -lt 10) {
    $procs = @(Get-WatchdogProcesses)
    if (-not $procs) { break }
    foreach ($p in $procs) {
        Write-Host "Zatrzymuje watchdoga (PID $($p.ProcessId))..."
        Stop-Process -Id $p.ProcessId -Force -ErrorAction SilentlyContinue
    }
    Start-Sleep -Milliseconds 500
}

if (Get-WatchdogProcesses) {
    Write-Error "Watchdog nadal dziala - nie udalo sie go zatrzymac."
    $failed = $true
} else {
    Write-Host "Watchdog zatrzymany."
}

$srv = Get-WsServer
if ($srv) { Write-Host "WS Monitor Serwer dziala dalej (PID $($srv.Id)) - zatrzymasz go przez stop-ws." }

exit ([int]$failed)
