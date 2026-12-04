# Backup of the WS Monitor project as one zip (28.11.2026, user: "kopia zapasowa i zip").
#
# In the zip:
#   projekt\  - the whole project folder WITHOUT what can be rebuilt or downloaded again:
#               server\...\bin and obj, firmware\build, tools\ffmpeg and tools\ffmpeg-pobrane
#               (ffmpeg 9.1 essentials, gyan.dev), __pycache__
#   dane\     - the server's data from %LOCALAPPDATA%\ws-monitor-serwer: settings.json and the Tuya
#               energy / history / state (no logs, no weather screenshots)
#   README-KOPIA.txt - what is where and how to restore
#
# The zip holds the Tuya keys (tuya.txt, tuya\urzadzenia.json): do not share it.
# Usage: powershell -ExecutionPolicy Bypass -File scripts\kopia-zapasowa.ps1 [-Dest <folder>]
param([string]$Dest = (Join-Path $env:USERPROFILE 'Desktop\RADIO\moje programy zipy'))

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem

$repo = Split-Path -Parent $PSScriptRoot
$data = Join-Path $env:LOCALAPPDATA 'ws-monitor-serwer'
New-Item -ItemType Directory -Force $Dest | Out-Null
$zipPath = Join-Path $Dest ("ws-monitor-serwer-kopia-{0}.zip" -f (Get-Date -Format 'yyyy-MM-dd_HHmm'))

# Relative paths (with a trailing backslash for folders) left out of the project.
$skipDirs = @('server\ws-monitor-serwer\bin\', 'server\ws-monitor-serwer\obj\', 'firmware\build\',
              'tools\ffmpeg\', 'tools\ffmpeg-pobrane\')
$dataFiles = @('settings.json', 'tuya-energia.json', 'tuya-historia.json', 'tuya-wilgotnosc.json', 'tuya-stan.json', 'tuya-plan.json', 'pogoda-historia.json')

function Add-File($zip, [string]$file, [string]$entry) {
    # Opened with sharing: the server and the poller may be writing these files.
    $src = [IO.File]::Open($file, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete)
    try {
        $e = $zip.CreateEntry($entry.Replace('\', '/'), [IO.Compression.CompressionLevel]::Optimal)
        $e.LastWriteTime = (Get-Item -LiteralPath $file).LastWriteTime
        $out = $e.Open()
        try { $src.CopyTo($out) } finally { $out.Dispose() }
    } finally { $src.Dispose() }
}

$zip = [IO.Compression.ZipFile]::Open($zipPath, [IO.Compression.ZipArchiveMode]::Create)
$count = 0; $bytes = 0
try {
    foreach ($f in Get-ChildItem -LiteralPath $repo -Recurse -File -Force) {
        $rel = $f.FullName.Substring($repo.Length + 1)
        if ($skipDirs | Where-Object { $rel.StartsWith($_, [StringComparison]::OrdinalIgnoreCase) }) { continue }
        if ($rel -match '\\__pycache__\\' -or $rel -like '*.pyc' -or $rel -like '*.tmp') { continue }
        Add-File $zip $f.FullName ('projekt\' + $rel)
        $count++; $bytes += $f.Length
    }
    foreach ($n in $dataFiles) {
        $p = Join-Path $data $n
        if (Test-Path -LiteralPath $p) { Add-File $zip $p ('dane\' + $n); $count++; $bytes += (Get-Item -LiteralPath $p).Length }
    }
    $readme = @"
Kopia zapasowa WS Monitor Serwer z $(Get-Date -Format 'yyyy-MM-dd HH:mm').

projekt\  = folder Documents\ws monitor serwer (bez zbudowanych plikow i bez ffmpeg)
dane\     = %LOCALAPPDATA%\ws-monitor-serwer (ustawienia serwera, energia i historia gniazdek Tuya)

UWAGA: zawiera klucze Tuya (projekt\tuya.txt, projekt\tuya\urzadzenia.json) - nie udostepniac.

Odtworzenie:
1. Rozpakuj projekt\ do Documents\ws monitor serwer, dane\ do %LOCALAPPDATA%\ws-monitor-serwer.
2. ffmpeg (ekran kamery): ffmpeg 9.1 "release essentials" z gyan.dev, ffmpeg.exe i ffprobe.exe
   do projektu, do tools\ffmpeg.
3. Serwer: dotnet build server\ws-monitor-serwer\WaveshareMonitor.csproj -c Release,
   potem scripts\start-ws-watchdog.cmd (raz, autostart) albo scripts\start-ws.cmd.
4. Firmware: scripts\build-firmware.ps1 -Ota <IP panelu>. Wymaga rdzenia esp32 3.3.8 w
   %LOCALAPPDATA%\ws-arduino (nie ma go w kopii - kopia z LOQ; z 3.3.11 obraz skacze).
5. Uslugi wspolne (pokretlo Ulanzi 7792, strona skanera 7793): zapisane w settings.json
   (SharedServices); serwer CYD jest wylaczony od 28.11.2026.
Szczegoly: projekt\docs\WAVESHARE-MONITOR.md
"@
    $e = $zip.CreateEntry('README-KOPIA.txt')
    $w = New-Object IO.StreamWriter($e.Open(), (New-Object Text.UTF8Encoding($false)))
    try { $w.Write($readme) } finally { $w.Dispose() }
} finally { $zip.Dispose() }

$zipMb = (Get-Item -LiteralPath $zipPath).Length / 1MB
"kopia: $zipPath"
"plikow: $count, przed spakowaniem {0:N1} MB, zip {1:N1} MB" -f ($bytes / 1MB), $zipMb
