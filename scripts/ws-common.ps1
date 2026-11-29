# Shared by start-ws, stop-ws, ws-watchdog and open-firewall: where the Waveshare Monitor server
# lives and how to launch it. Dot-sourced, never run on its own. Same scheme as the CYD
# Monitor's cyd-common.ps1, with its own names, so the two servers never touch each other.

$wsRepo   = Split-Path -Parent $PSScriptRoot
$wsExe    = Join-Path $wsRepo 'server\ws-monitor-serwer\bin\Release\net10.0-windows\ws-monitor-serwer.exe'
# The release zip has no build folder: its single-file exe sits next to scripts\ (since 29.11).
if (-not (Test-Path $wsExe) -and (Test-Path (Join-Path $wsRepo 'ws-monitor-serwer.exe'))) {
    $wsExe = Join-Path $wsRepo 'ws-monitor-serwer.exe'
}
$wsLogDir = Join-Path $env:LOCALAPPDATA 'ws-monitor-serwer'
$wsTask   = 'WS-Monitor-Serwer-Watchdog'

function Get-WsServer {
    Get-Process -Name ws-monitor-serwer -ErrorAction SilentlyContinue
}

# Returns the new process id, or 0 on failure. Launched through WMI so it is neither a child of
# the shell that started it nor of the scheduled task (closing either must not take it down);
# hidden, because a click into a visible console (selection mode) blocks the frame loop's
# console writes. WMI-created processes run in the caller's interactive session, which Desktop
# Duplication and touch injection both need.
function Start-WsServer {
    $si = New-CimInstance -ClassName Win32_ProcessStartup -ClientOnly -Property @{ ShowWindow = [uint16]0 }
    $r = Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{
        CommandLine               = '"' + $wsExe + '"'
        CurrentDirectory          = Split-Path $wsExe
        ProcessStartupInformation = $si
    }
    if ($r.ReturnValue -ne 0) { return 0 }
    [int]$r.ProcessId
}
