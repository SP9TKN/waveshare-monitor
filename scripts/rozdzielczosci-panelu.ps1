# Adds the panel's own resolutions to the Parsec virtual display driver: 800x448 (the panel's
# picture pixel for pixel), 1024x576 and 640x360 (everything a quarter larger), all at 60 Hz.
# The driver only offers its preset list (1280x720 and up) plus up to five custom modes from
# HKLM\SOFTWARE\Parsec\vdd\0..4 (values width, height, hz), which it reads when a virtual display
# is added - so they take effect the next time the server starts with --virtual. Slots 0-2 are
# used; other slots are left as they are. Needs administrator rights; the .cmd wrapper asks.

$ErrorActionPreference = 'Stop'
$base = 'HKLM:\SOFTWARE\Parsec\vdd'
$modes = @(
    @{ Slot = '0'; W = 800;  H = 448; Hz = 60 },
    @{ Slot = '1'; W = 1024; H = 576; Hz = 60 },
    @{ Slot = '2'; W = 640;  H = 360; Hz = 60 }
)

try {
    foreach ($m in $modes) {
        $key = Join-Path $base $m.Slot
        if (-not (Test-Path $key)) { New-Item -Path $key -Force | Out-Null }
        New-ItemProperty -Path $key -Name 'width'  -Value $m.W  -PropertyType DWord -Force | Out-Null
        New-ItemProperty -Path $key -Name 'height' -Value $m.H  -PropertyType DWord -Force | Out-Null
        New-ItemProperty -Path $key -Name 'hz'     -Value $m.Hz -PropertyType DWord -Force | Out-Null
        Write-Host ("Dodano tryb {0}x{1} @ {2} Hz (slot {3})" -f $m.W, $m.H, $m.Hz, $m.Slot) -ForegroundColor Green
    }
} catch {
    Write-Host "Nie udalo sie zapisac rejestru: $($_.Exception.Message)" -ForegroundColor Red
    Write-Host 'Uruchom rozdzielczosci-panelu.cmd (prosi o uprawnienia administratora).'
    exit 1
}
Write-Host ''
Write-Host 'Gotowe. Nowe rozdzielczosci sterownik wczyta przy nastepnym utworzeniu ekranu panelu.'
exit 0
