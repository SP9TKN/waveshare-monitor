<#
.SYNOPSIS
  Compiles the Waveshare ESP32-S3-Touch-LCD-7 monitor firmware and uploads it over USB or WiFi.

.DESCRIPTION
  Uses an arduino-cli that is already there, with an esp32 core (3.3.x) that is already
  installed, and LovyanGFX 1.2.29 + JPEGDEC 1.8.4 (the versions the CYD monitor's firmware is
  built with). Nothing is installed and nothing outside this folder is changed; PlatformIO is
  not involved. Looked for in this order:
    1. -ArduinoCli / -ArduinoConfig, when given;
    2. this project's own tools\arduino-cli\arduino-cli.exe with the panel's own toolchain
       %LOCALAPPDATA%\ws-arduino\arduino-cli.yaml (esp32 core 3.3.8 - with 3.3.11 the LCD jumps)
       - this is what the 710q has (since 28.11; before, the CYD project's copy was used);
    3. arduino-cli on PATH, then the one inside Arduino IDE 2 (default Arduino15 data).
  The libraries come from firmware\libraries when that folder exists, otherwise from the
  arduino-cli configuration's own library folder.

.PARAMETER ArduinoCli
  Path of arduino-cli.exe to use.

.PARAMETER ArduinoConfig
  Its configuration file (--config-file), when it does not use the default one.

.PARAMETER Port
  Serial port, e.g. COM7. Auto-detected when omitted, but only among this board's own bridges
  (the CH343P on its "UART" port, VID 1A86 PID 55D3, or the ESP32-S3's own USB, VID 303A);
  pass it explicitly on a PC with other ESP32 boards attached.

.PARAMETER Ota
  Upload over WiFi instead: the panel's IP address. Uses the settings page's /update.

.PARAMETER CompileOnly
  Build without touching the board.

.PARAMETER PclkPos
  Clock the panel on the rising PCLK edge. Waveshare's FAQ: a reddish or noisy picture means the
  default (falling edge) is right; try this only if colours are wrong with the default.

.PARAMETER TouchSwapXY / TouchMirrorX / TouchMirrorY
  For a unit whose touch controller reports its axes swapped or mirrored against the picture
  (check with the settings page's /api/state touchX/touchY while pressing a corner).

.PARAMETER NoWeb / NoUdp / NoOta
  Diagnostics: leave out the settings web server, the UDP data plane (pixels over TCP only), or
  the firmware update over WiFi.
#>
[CmdletBinding()]
param(
    [string]$ArduinoCli,
    [string]$ArduinoConfig,
    [string]$Port,
    [string]$Ota,
    [switch]$CompileOnly,
    [switch]$PclkPos,
    [switch]$TouchSwapXY,
    [switch]$TouchMirrorX,
    [switch]$TouchMirrorY,
    [switch]$NoWeb,
    [switch]$NoUdp,
    [switch]$NoOta
)

$ErrorActionPreference = 'Stop'

$repo   = Split-Path -Parent $PSScriptRoot
$sketch = Join-Path $repo 'firmware\waveshare-monitor'
$libs   = Join-Path $repo 'firmware\libraries'
$build  = Join-Path $repo 'firmware\build'
$bin    = Join-Path $build 'waveshare-monitor.ino.bin'

$acli = $ArduinoCli
$ownCli  = Join-Path $repo 'tools\arduino-cli\arduino-cli.exe'
$ownYaml = Join-Path $env:LOCALAPPDATA 'ws-arduino\arduino-cli.yaml'
if (-not $acli -and (Test-Path $ownCli) -and (Test-Path $ownYaml)) {
    $acli = $ownCli
    if (-not $ArduinoConfig) { $ArduinoConfig = $ownYaml }
}
if (-not $acli) { $acli = (Get-Command arduino-cli -ErrorAction SilentlyContinue).Source }
if (-not $acli) {
    $acli = Join-Path $env:LOCALAPPDATA 'Programs\Arduino IDE\resources\app\lib\backend\resources\arduino-cli.exe'
}
if (-not (Test-Path $acli)) { throw "nie znalazlem arduino-cli (-ArduinoCli, tools\arduino-cli, PATH, Arduino IDE)" }
$cfgArgs = @()
if ($ArduinoConfig) { $cfgArgs = @('--config-file', $ArduinoConfig) }
$libArgs = @()
if (Test-Path $libs) { $libArgs = @('--libraries', $libs) }

# Board options, all of which matter:
#   PSRAM=enabled (OPI)  - the frame buffer (768 KB) lives there
#   FlashSize=16M, PartitionScheme=app3M_fat9M_16MB - two 3 MB app slots, so the firmware can be
#                          updated over WiFi
#   USBMode=hwcdc, CDCOnBoot=default - Serial is UART0 on the CH343 port
$fqbn = 'esp32:esp32:waveshare_esp32_s3_touch_lcd_7:PSRAM=enabled,FlashSize=16M,' +
        'PartitionScheme=app3M_fat9M_16MB,FlashMode=qio,CPUFreq=240,USBMode=hwcdc,' +
        'CDCOnBoot=default,UploadSpeed=921600'

$flags = "-DWS_PCLK_ACTIVE_NEG=$([int](-not $PclkPos.IsPresent)) " +
         "-DWS_TOUCH_SWAP_XY=$([int]$TouchSwapXY.IsPresent) -DWS_TOUCH_MIRROR_X=$([int]$TouchMirrorX.IsPresent) " +
         "-DWS_TOUCH_MIRROR_Y=$([int]$TouchMirrorY.IsPresent) -DWS_NO_WEB=$([int]$NoWeb.IsPresent) " +
         "-DWS_NO_UDP=$([int]$NoUdp.IsPresent) -DWS_OTA=$([int](-not $NoOta.IsPresent))"

Write-Host "kompilacja firmware..." -ForegroundColor Cyan
Write-Host "  arduino-cli : $acli $(if ($ArduinoConfig) { "(konfiguracja $ArduinoConfig)" })"
Write-Host "  biblioteki  : $(if ($libArgs) { $libs } else { 'z konfiguracji arduino-cli' })"
Write-Host "  flagi       : $flags"
& $acli @cfgArgs compile --fqbn $fqbn @libArgs --build-path $build `
    --build-property "compiler.cpp.extra_flags=$flags" --warnings default $sketch
if ($LASTEXITCODE -ne 0) { throw "kompilacja nie powiodla sie" }

if ($CompileOnly) {
    Write-Host "gotowe (bez wgrywania): $bin" -ForegroundColor Green
    exit 0
}

if ($Ota) {
    Write-Host "wgrywanie przez WiFi na $Ota..." -ForegroundColor Cyan
    & curl.exe --fail --silent --show-error -F "firmware=@$bin" "http://$Ota/update"
    if ($LASTEXITCODE -ne 0) { throw "wgrywanie przez WiFi nie powiodlo sie" }
    Write-Host "`ngotowe - panel uruchamia sie ponownie." -ForegroundColor Green
    exit 0
}

if (-not $Port) {
    # Only this board's own bridges: the CH343P on its UART port (VID 1A86, PID 55D3) or the
    # ESP32-S3's own USB (VID 303A). Deliberately not CH340/CP210x: other devices on the same PC
    # (a PTT trigger, a LoRa board) use those, and flashing one of them by mistake destroys it.
    $candidates = @(Get-PnpDevice -PresentOnly -Class Ports -ErrorAction SilentlyContinue |
        Where-Object { $_.InstanceId -match 'VID_1A86&PID_55D3|VID_303A' })
    if ($candidates.Count -eq 0) { throw "nie znalazlem plytki - podaj -Port COMx" }
    if ($candidates.Count -gt 1) {
        Write-Host "kilka kandydatow:" -ForegroundColor Yellow
        $candidates | ForEach-Object { Write-Host "  $($_.FriendlyName)" }
        throw "podaj -Port COMx"
    }
    if ($candidates[0].FriendlyName -match '\((COM\d+)\)') { $Port = $Matches[1] }
    else { throw "nie umiem odczytac numeru portu - podaj -Port COMx" }
    Write-Host "wykryty port: $Port" -ForegroundColor Cyan
}

Write-Host "wgrywanie na $Port..." -ForegroundColor Cyan
& $acli @cfgArgs upload -p $Port --fqbn $fqbn --input-dir $build $sketch
if ($LASTEXITCODE -ne 0) {
    throw "wgrywanie nie powiodlo sie - jesli plytka nie wchodzi w tryb bootloadera: przytrzymaj BOOT, " +
          "nacisnij RESET, pusc BOOT i sprobuj ponownie"
}

Write-Host "gotowe. Przy pierwszym uruchomieniu panel wystawi siec WiFi " -ForegroundColor Green -NoNewline
Write-Host "WS-Monitor-Setup" -ForegroundColor Yellow
Write-Host "  polacz sie z nia i otworz http://192.168.4.1 aby podac dane swojej sieci."
