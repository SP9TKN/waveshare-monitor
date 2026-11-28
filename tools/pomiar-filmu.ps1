# Measures how a film plays on the Waveshare panel: samples the panel's /api/state and the
# server's live gauge (gauge.txt) every $Step seconds for $Seconds, then prints a summary.
# Read only: changes nothing on the panel or the server. ASCII on purpose (PowerShell 5.1).
#   powershell -ExecutionPolicy Bypass -File tools\pomiar-filmu.ps1 [-Seconds 30] [-Panel 192.168.0.234]
param(
    [int]$Seconds = 30,
    [int]$Step = 3,
    [string]$Panel = '192.168.0.234'
)

$gauge = Join-Path $env:LOCALAPPDATA 'ws-monitor-serwer\gauge.txt'

function Get-PanelState {
    try { (Invoke-WebRequest -Uri "http://$Panel/api/state" -TimeoutSec 4 -UseBasicParsing).Content | ConvertFrom-Json }
    catch { $null }
}

$rows = @()
$prev = Get-PanelState
$t0 = Get-Date
while (((Get-Date) - $t0).TotalSeconds -lt $Seconds) {
    Start-Sleep -Seconds $Step
    $cur = Get-PanelState
    if (-not $cur -or -not $prev) { $prev = $cur; continue }
    $dt = [Math]::Max(1, $cur.uptime - $prev.uptime)
    $f = $cur.film; $p = $prev.film
    $d0 = $f[0] - $p[0]; $d1 = $f[1] - $p[1]
    $line = ''
    if (Test-Path $gauge) { $line = (Get-Content $gauge -Raw) }
    $filmSent = 0.0
    if ($line -match 'FILM\s+([\d\.,]+)/s') { $filmSent = [double]($Matches[1] -replace ',', '.') }
    $rect = ''
    if ($line -match '\[(\d+),(\d+) (\d+)x(\d+)\]') { $rect = "$($Matches[3])x$($Matches[4]) kafli" }
    $enc = ''
    if ($line -match 'kod\s+([\d\.,]+) ms') { $enc = $Matches[1] }
    $row = [pscustomobject]@{
        czas      = (Get-Date -Format 'HH:mm:ss')
        panelFps  = $cur.deviceFps
        kBs       = $cur.kbps
        filmWysl  = $filmSent
        pasy0     = [int]($d0 / $dt)
        pasy1     = [int]($d1 / $dt)
        msPas0    = if ($d0) { [Math]::Round(($f[2] - $p[2]) / 1000.0 / $d0, 1) } else { 0 }
        msPas1    = if ($d1) { [Math]::Round(($f[3] - $p[3]) / 1000.0 / $d1, 1) } else { 0 }
        zajety0   = [Math]::Round(($f[2] - $p[2]) / 10000.0 / $dt)
        zajety1   = [Math]::Round(($f[3] - $p[3]) / 10000.0 / $dt)
        porzucone = $f[4] - $p[4]
        zajete    = $f[5] - $p[5]
        stare     = $f[6] - $p[6]
        bledy     = $f[7] - $p[7]
        cpu0      = $cur.cpu0
        cpu1      = $cur.cpu1
        kodMs     = $enc
        prost     = $rect
    }
    $rows += $row
    $prev = $cur
}

$rows | Format-Table -AutoSize | Out-String -Width 250
if ($rows.Count -gt 0) {
    $fs = $rows | ForEach-Object { $_.filmWysl } | Sort-Object
    $pf = $rows | ForEach-Object { $_.panelFps } | Sort-Object
    "film wyslany [kl/s]: min {0}  mediana {1}  max {2}" -f $fs[0], $fs[[int]($fs.Count / 2)], $fs[-1]
    "panel fps          : min {0}  mediana {1}  max {2}" -f $pf[0], $pf[[int]($pf.Count / 2)], $pf[-1]
    $last = Get-PanelState
    if ($last) { "stos dekoderow (B wolne): {0} / {1}, RAM wolny {2} B, skoki ekranu {3}" -f $last.film[8], $last.film[9], $last.heapFree, $last.lcdJumps }
}
