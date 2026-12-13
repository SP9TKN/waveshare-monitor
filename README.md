# WS-Monitor

> 🇵🇱 Polish version: [README.pl.md](README.pl.md)

<!-- ecosystem-link:aprs -->
📡 Part of the **SP9TKN APRS station** — see [how the pieces work together](#part-of-the-sp9tkn-aprs-station).

<!-- ecosystem-link:sdr -->
📻 Part of the **SP9TKN SDR scanner** — see [how the pieces work together](#part-of-the-sp9tkn-sdr-scanner).

> [!IMPORTANT]
> **🇵🇱 The program is in Polish** — the panel screens, the web pages and the messages. The code comments and this
> README are in English; the full technical description, [docs/WAVESHARE-MONITOR.md](docs/WAVESHARE-MONITOR.md), is in
> Polish.

**A Waveshare ESP32-S3-Touch-LCD-7 (7", 800×480) as a wireless touch monitor and control panel for a Windows PC.**
The desktop goes over Wi-Fi, scaled down from full resolution on the GPU; a finger on the glass is a real Windows
touch; a video in a window plays at about 30 fps. Next to the mirror the panel has its own screens: the SDR Oxide
scanner with its I/Q buffer, weather, the power use of Tuya smart plugs with a UPS and a 3D printer among them, two
cameras and settings. It grew out of
[CYD-Monitor](https://github.com/SP9TKN/cyd-monitor) (a 2.8" panel) and took over its jobs at the author's station on
28 November 2026.

<p align="center">
  <img src="docs/images/mirror-sdr-oxide.png" width="49%" alt="The panel mirroring the PC: SDR Oxide with both receivers, under the panel's own top bar">
  <img src="docs/images/scanner.png" width="49%" alt="The panel's scanner screen: 2 m and 70 cm radios scanning, with spectrum and waterfall">
</p>
<p align="center"><sub>Left: the mirror — SDR Oxide on the PC's monitor, as the panel shows it under its own top bar.
Right: the panel's scanner screen — both radios with spectrum, waterfall and the controls, here stopped on amateur
channels (STOP in red; while a scan runs START is green). Every picture of the panel in this README is its own
screenshot (<code>/api/screen.bmp</code>).</sub></p>

## What it does

| | |
|---|---|
| **Mirror** | the Windows desktop on the panel over Wi-Fi: 1920×1080 averaged down to 800×448 on the GPU; two-finger zoom reads the full-resolution desktop, so text gets sharper, not blurrier; a 1:1 magnifier around the cursor |
| **Real touch** | one finger is a Windows touch (tap = click, hold = right click, drag); or **touchpad mode**, like a laptop's |
| **FILM mode** | finds a window with a video by itself and sends it as JPEG bands that the panel decodes on both cores: ~30 fps on half the screen, no tearing (three frame buffers) |
| **APRS** | a simplified view of the [APRSBox](https://github.com/SP9TKN/APRSBox) station on the same PC: the map with APRSBox's layers and station cards (path, distance, motion, weather), tracks and RF paths drawn exactly as APRSBox's map draws them and with its settings; Direwolf's packets; the audio waterfall with listening / transmitting lamps as in Audio PTT; messages and the APRS journal's daily and monthly reports to read; a beacon on demand through APRSBox's own queue (two taps); a bubble on every screen when a message to the own station comes in. The map zooms with two fingers, a double tap zooms in and a long touch zooms out (the same with the mouse in the browser view); the audio waterfall is drawn by the panel itself, smoothly; messages and reports read on the panel are marked read in APRSBox too, and the Reports tab lights orange while a new report waits. Coming back to the screen shows its last picture at once. The server only reads APRSBox's database (and marks messages and reports read through APRSBox's own code) |
| **Scanner** | SDR Oxide: both radios with spectrum and waterfall in SDR Oxide's own palette, START / STOP / NEXT / MUTE by SDR Oxide's real scanner state, the digital-voice line (DMR talk group, D-Star) from SDR Oxide's decoder; a double tap opens the **lupa** — one radio over the whole screen (waterfall, spectrum or both), a levels bar, a BW slider, CENTER and the frequency set by finger; the I/Q buffer with a coloured timeline and the list of transmissions; a bubble with the channel on every transmission, on every screen but settings |
| **Power** | Tuya smart plugs read on the home network every 5 s (the Tuya cloud only as a fallback): W, A, V, kWh and cost today and this month, 24 h and 30-day charts, switching on and off |
| **UPS** | an APC Smart-UPS read through a NUT server on the router: runtime, battery, load, mains and output, charts of the session, 24 h, 7 and 30 days, a battery assessment, tests, commands and settings; it sleeps at 0 W when its Tuya plug is switched off and wakes with it |
| **3D printer** | a Prusa MK3S+ through a small bridge on the router: progress, time left, temperatures, the files on its card (a tap prints one), heating, homing, pause / resume / cancel, the console and charts |
| **Cameras** | a Tuya camera over RTSP (pan / tilt, night vision, privacy and the other switches) and a small battery camera (PPRPC): live picture and sound, its SD card played back on a timeline, and **motion recording done by the server** — MP4 clips with 5 s before the motion |
| **Panel in a browser** | `http://<server>:7804/ekran` shows exactly what the panel shows and passes clicks, holds, drags and the mouse wheel to the panel as a finger |
| **Weather** | the weather pages of a [BresserWX](https://github.com/SP9TKN/bresser-weather-receiver) station on the home network |
| **Settings** | on the panel, on the panel's web page and on the server's own page; light or dark theme for every screen; 180° or portrait |
| **Shared services** | the Ulanzi D100H dial bridge and the scanner web page, taken over from CYD-Monitor |

## Screens

The icons in the top bar switch the screens: mirror, APRS, scanner, weather, power, camera and settings; then mute all,
magnifier, light / dark theme and screen off. The magnifier works on every screen: on the panel's own screens it doubles
the picture and a finger moves it around.

<p align="center"><img src="docs/images/lupa.png" width="80%" alt="The lupa: the 70 cm radio over the whole screen, spectrum above the waterfall, the levels bar on the right"></p>
<p align="center"><sub><b>The lupa</b> — one radio over the whole screen, here 70 cm receiving on 438.3625 MHz. The strip:
state (tap = start / stop the scan), level, frequency between the channel arrows, the BW slider, CENTER and the
2 m / 70 cm switch. The red line is the tuned frequency: hold it for half a second and it turns gold and follows the
finger (or hold anywhere and it comes there); the radio retunes when the finger lifts. The dashed lines are the
filter's edges (one-sided for SSB). Right: the waterfall's floor and top colour, as in SDR# — the panel redraws the
waterfall it keeps, so a change shows at once; under it the palette and WODOSPAD / WIDMO / OBA (waterfall, spectrum,
both). Two fingers zoom up to 10×.</sub></p>

| | |
|---|---|
| <img src="docs/images/buffer-dark.png" width="400" alt="I/Q buffer, dark theme"><br>**I/Q buffer** — SDR Oxide's recordings of one radio, newest on top; a tap plays it through the PC's speakers | <img src="docs/images/buffer-light.png" width="400" alt="I/Q buffer, light theme"><br>**The same in the light theme** — the moon icon switches every screen at once |
| <img src="docs/images/weather.png" width="400" alt="Weather screen"><br>**Weather** — a BresserWX station's page with its own dark / light switch; top right, a scanner bubble (blurred: a channel outside the amateur bands) | <img src="docs/images/power.png" width="400" alt="Power screen with eight plugs"><br>**Power** — eight Tuya plugs read every 5 s, each with its 24 h chart (names and readings blurred) |
| <img src="docs/images/power-card-light.png" width="400" alt="One plug's card"><br>**One plug** — readings, 24 h and 30-day charts, switching on and off (light theme; name and readings blurred) | <img src="docs/images/settings-light.png" width="400" alt="Settings screen, light theme"><br>**Settings** — sliders take the value when the finger lifts; the list scrolls |

The camera screen is not shown here: it looks into the author's home.

### UPS and 3D printer

Both sit on the power screen as two more tiles, next to the plugs that feed them; a tap opens a card laid out like a
plug's: the readings on the left, tabs on the right. The same two control panels are on the panel's web page.

<p align="center"><img src="docs/images/power-ups-printer.png" width="80%" alt="The power screen with the UPS tile and the printer tile; the other plugs blurred"></p>
<p align="center"><sub>The power screen: top right the UPS (charge, runtime, its own load), bottom the printer's tile
(progress, nozzle and bed, time left). The other plugs, the sums and the file's name are blurred.</sub></p>

| | |
|---|---|
| <img src="docs/images/ups-card-charts.png" width="400" alt="UPS card, charts"><br>**UPS — charts**: mains voltage, the printer's power next to the power taken from the plug (the difference is the UPS's own loss), battery charge (worked out from the battery's voltage), voltage and temperature, for the session, 24 h, 7 or 30 days | <img src="docs/images/ups-card-history.png" width="400" alt="UPS card, history"><br>**UPS — history**: the print sessions, what the UPS itself used, the battery's assessment (from its tests and runtime over time) and the events |
| <img src="docs/images/ups-card-commands.png" width="400" alt="UPS card, commands"><br>**UPS — commands**: battery tests, the LED and beeper test, the printer's power (the UPS's output) on, off or restarted, sleep now; the risky ones need a second tap | <img src="docs/images/printer-card.png" width="400" alt="Printer card, the print"><br>**Printer — the print**: progress, time left and the end, the temperatures, the power; pause and cancel |
| <img src="docs/images/printer-card-charts.png" width="400" alt="Printer card, charts"><br>**Printer — charts**: nozzle and bed (dashed: the set temperature) and the plug's power, for the session, the print or 24 h | <img src="docs/images/web-panel-mirror.png" width="400" alt="The panel in a browser"><br>**The panel in a browser** (`/ekran`): the panel's bar and picture; a click is a tap on the panel |

<p align="center">
  <img src="docs/images/web-ups.png" width="45%" alt="The UPS control panel on the web page">
  <img src="docs/images/web-printer.png" width="45%" alt="The printer control panel on the web page">
</p>
<p align="center"><sub>The same on the panel's web page: the UPS (left) and the printer (right), each folded into one status
line until opened.</sub></p>

How the UPS is kept: it stays off most of the time (it draws about 30 W itself) and its Tuya plug switches it on only
for printing. While the plug is on, `ups\ups.py` reads it every 5 s; when the plug goes off, the UPS goes onto its
battery, the script measures the battery's voltage drop under load for a moment and then sends the UPS to sleep
(`shutdown.return`): 0 W, the battery is not drained, and the output comes back by itself when the plug is switched on
again. It only ever does that when the plug was just switched off on the home network **and** the UPS is on battery —
a power cut with the plug on is an event, never a reason to sleep.

### Mini camera: motion recording on the server

The small battery camera records to its own card all the time (a ring of about two hours) and reports motion only
to its vendor's cloud. So the server watches the live picture itself: every 0.4 s a frame shrunk to 80×60 grey is
compared with a slowly following background (a change of the whole picture's brightness, as when the night vision
switches, is taken out), and when more than 1.2 % of it changed twice in a row an MP4 clip starts — with the 5 s before
the motion and until 30 s after the last one, at most 10 minutes. The clips are kept for 30 days. Every number is in a
plain text file next to the recordings (`ustawienia kamery.txt`, read again within 5 s of a change), and the motion
times show as orange marks on the panel's timeline of the card's recordings. The camera stays on its charger: on
battery it sleeps and wakes only for its app.

## Quick start — ready-made files

1. Download the firmware image from **[Releases](https://github.com/SP9TKN/waveshare-monitor/releases)** and write it
   **at address 0x0** through the board's **UART** USB port (CH343): in the browser with
   [esptool-js](https://espressif.github.io/esptool-js/), or
   `python -m esptool --chip esp32s3 --port COMx --baud 921600 write_flash 0x0 <file>.bin`.
2. The panel opens a Wi-Fi network **`WS-Monitor-Setup`** — join it with a phone, open `http://192.168.4.1` and enter
   your 2.4 GHz Wi-Fi (leave the server IP empty).
3. On the PC unpack the server zip from Releases (for example to `C:\WS-Monitor`; no .NET installation needed), run
   `scripts\open-firewall.cmd` once as administrator, then `scripts\start-ws.cmd` — or
   `scripts\start-ws-watchdog.cmd` for autostart. The panel finds the server by itself within a few seconds.

The power and camera screens need a Tuya cloud project and Python — see
[Tuya plugs and camera](#4-tuya-plugs-and-camera-optional) below.

## How it works

```mermaid
flowchart TB
    subgraph PC["Windows PC — ws-monitor-serwer (C#, .NET 10)"]
        DUP["DXGI Desktop<br/>Duplication"] --> GPU["GPU area average<br/>→ 800×448"] --> LUT["brightness / contrast / gamma<br/>→ RGB565"] --> ENC["changed 16×16 tiles<br/>(lossless)"]
        FILM["moving window found<br/>→ JPEG bands 64 px"]
        SCR["panel screens drawn on the server:<br/>scanner, power, camera, settings"]
        INJ["touch injection<br/>(InjectTouchInput)"]
        POLL["tuya/poller.py<br/>plugs every 5 s"]
    end
    subgraph WS["Waveshare 7 in — ESP32-S3 firmware"]
        RX["udpRxTask<br/>Wi-Fi receive"] --> DEC["tile decoder<br/>+ esp_new_jpeg on both cores"] --> FB["3 frame buffers<br/>in PSRAM → RGB LCD"]
        BAR["top bar, waterfall rows"]
        TOUCH["GT911 touch<br/>5 points"]
    end
    ENC -->|"UDP pixels (TCP fallback)"| RX
    FILM -->|"UDP film bands"| RX
    SCR --> ENC
    POLL --> SCR
    TOUCH -->|"TCP touches, gestures"| INJ
```

The server captures the desktop with DXGI Desktop Duplication, scales it on the GPU with an exact area average (a
1920×1080 desktop is 2.4× bigger than the panel) and sends only the 16×16 tiles that changed, losslessly, over UDP
with acknowledgements; when UDP goes quiet for 3 s it falls back to TCP and offers UDP again after 5, 10, 20… 60 s.
The panel's own screens are drawn by the server into the same canvas, so the panel only has to decode tiles, draw
its top bar and scroll the scanner's waterfall. Protocol and every number in this README:
[docs/WAVESHARE-MONITOR.md](docs/WAVESHARE-MONITOR.md) (in Polish).

## Why it is built this way

### FILM mode: from 6–7 to 30 frames per second

A video sent the normal way — JPEG strips 16 px high, one datagram each, decoded by JPEGDEC on one core — reached
**6–7 fps**: the panel decoded about 1 million pixels per second, and half the screen at 30 fps needs 5.4 million.
FILM mode changes three things:

* **The server finds the video itself:** a tile that changed in at least 6 of the last 8 frames, a solid block of at
  least 6 % of the screen, edges trimmed to at least 80 % motion. At the first scene cut the rectangle grows to the
  whole window of the video (only inside the same Windows window, so a scrolling window next to it does not count).
* **Bands, not strips:** the rectangle goes as bands 64 px high and up to 400 px wide, each its own 4:2:0 JPEG with
  its own quantisation tables, outside the acknowledgement window, never resent — a late band is just skipped.
* **Both cores decode:** the panel decodes with Espressif's **esp_new_jpeg** (about 2× faster than JPEGDEC), 16 lines
  at a time, on whichever core has the shorter queue.

| Measured on 27.11.2026 (240 MHz, Wi-Fi −45 dBm) | sent | shown on the panel |
|---|---|---|
| 60 Hz animation, left half of the screen (400×432) | 30.0 fps | **29.9 fps** |
| YouTube 25 fps video (480×320) | 25–28 fps | **26–28 fps** |
| the whole screen as a film (800×448) | — | 16–19 fps (both cores 85–95 % busy) |

### Three frame buffers: no tearing, no jumps

The LCD refreshes its frame buffer about 39 times a second regardless of what is being written, so a fast change
used to show a dividing line. The panel now has **three frame buffers** (3 × 768 KB of PSRAM): a film frame is decoded
into a buffer the screen is not showing, and the panel switches to it at the next refresh once every band is in.
Measured: film in a window 24 whole frames per second, mirror 31, 0 torn frames.

### Waterfalls and spectrum drawn by the panel

The scanner's waterfalls used to travel as tiles like everything else. Now the panel keeps every waterfall itself as
dB codes, one byte per pixel, with a colour table from the server: a new row is one byte per column, and moving the
floor or the top colour sends only a new table — the panel recolours the whole waterfall it holds at once. A spectrum
line is about a kilobyte (its row in every column, the grid rows, the filter's edges and the tuned frequency as marks)
instead of ~500 KB/s of tiles, and the panel redraws only what moved: a moved mark gets its old and new columns
redrawn whole in one go, so the line never shows half in the old place. While two fingers zoom the lupa the panel
stretches what it keeps, and it keeps the lupa of both radios current, so the lupa opens from its own memory.

### arduino-esp32 3.3.8, not newer

Built with core **3.3.11** the picture **jumps** now and then; with **3.3.8** it does not. `scripts\build-firmware.ps1`
uses its own toolchain with 3.3.8, and the panel counts any jumps it still sees (`lcdJumps` in `/api/state`).

### Plugs on the home network, not the cloud

The Tuya cloud's free quota (~26 000 calls a month) allows one reading every few minutes, so the plugs are read over
the home network every 5 s, in parallel, with [tinytuya](https://github.com/jasonacox/tinytuya). Three things were
needed for readings that do not lie:

* **Ask for fresh values.** A Tuya metering plug answers a plain status request with the **same old W / A / V** until
  it is asked to refresh them (`UPDATEDPS`); one plug showed 167.7 W for an hour while it drew 138–144 W.
* **One connection for older plugs.** Protocol 3.3 plugs hung after about an hour of a new connection every 5 s; they
  now keep **one persistent connection**, and everything they push by themselves is read off it every round.
* **Coming back by themselves.** A plug that stops answering is read from the cloud (every 3 min) until it is heard
  on the network again: from its UDP announcements (protocol 3.3 / 3.4) or from a knock on its last address every
  30 s (protocol 3.5 plugs never announce).

Energy is the integral of power, stored in `%LOCALAPPDATA%\ws-monitor-serwer`; the poller runs even when the panel is
off, so nothing is missed.

## Touch and gestures

| On the mirror | Touch mode (default) | Touchpad mode |
|---|---|---|
| one finger, tap | click | left click where the cursor is |
| one finger, hold | right click | — |
| one finger, move | drag / scroll in touch-aware programs | moves the cursor (a fast move up to 2× further) |
| two quick taps | double click | double click |
| tap, then move | — | drag with the left button held |
| two fingers, tap | — | right click |
| two fingers, spread / pinch / move | zoom and pan the picture (up to 2 panel pixels per desktop pixel) | the same |

The first finger reaches Windows only after 90 ms or when it moves, so the first finger of a two-finger gesture
clicks nothing. When zoomed, the view **glides** after the cursor (time constant 0.25 s, at most 600 panel px/s)
instead of jumping with it.

| On the scanner | |
|---|---|
| double tap on a radio's waterfall | the lupa of that radio (the magnifier in the top bar: the lupa of 2 m); a double tap in the lupa goes back |
| in the lupa: hold the red line for 0.5 s | it turns gold and follows the finger; the radio retunes when the finger lifts (lifted where it came down: nothing changes) |
| in the lupa: hold anywhere for 0.5 s | the line comes under the finger, then as above |
| in the lupa: two fingers | zoom up to 10× and move along the band |
| the arrows in the lupa's strip | previous / next channel, past the channels taken out of the scan |
| the state in the lupa's strip | starts or stops the scan |
| CENTER | the window round the tuned frequency — after a finger moved the line nothing moves by itself |

## Running from source

### 1. Firmware

```powershell
$esp = 'https://espressif.github.io/arduino-esp32/package_esp32_index.json'
arduino-cli core update-index --additional-urls $esp
arduino-cli core install esp32:esp32@3.3.8 --additional-urls $esp
arduino-cli lib install "LovyanGFX@1.2.29" "JPEGDEC@1.8.4"
powershell -ExecutionPolicy Bypass -File scripts\build-firmware.ps1
```

esp_new_jpeg comes with this repository (`firmware/libraries/esp_new_jpeg`). The script finds the board on its
**UART** port by itself (CH343, VID 1A86 PID 55D3) and leaves other serial devices alone. Later updates go over
Wi-Fi: `-Ota <panel IP>`, or a `.bin` on the panel's web page. Wrong colours: `-PclkPos`; touch in the wrong place:
`-TouchSwapXY`, `-TouchMirrorX`, `-TouchMirrorY`.

### 2. Wi-Fi on the panel

At the first start the panel opens the **`WS-Monitor-Setup`** network: join it and open `http://192.168.4.1`. When it
cannot connect later, it shows a **USTAWIENIA WIFI** (Wi-Fi settings) button for 10 s.

### 3. Server

```powershell
dotnet build server\ws-monitor-serwer -c Release
scripts\open-firewall.cmd          # once, as administrator
scripts\start-ws.cmd               # or scripts\start-ws-watchdog.cmd: autostart + restart if it stops
```

| File | What it does |
|---|---|
| `start-ws` / `stop-ws` | starts / stops the server itself (hidden, independent of any window) |
| `start-ws-watchdog` / `stop-ws-watchdog` | turns on / off the *WS-Monitor-Serwer-Watchdog* task: at logon and then every 30 s it checks that the server runs and starts it; it also restarts Ulanzi Studio when the dial loses its link |
| `open-firewall` | firewall rules for the server, local subnet only |
| `rozdzielczosci-panelu` | adds 640×360, 800×448 and 1024×576 to the Parsec virtual monitor (only with `--virtual`) |
| `build-firmware` | builds and uploads the firmware (USB or `-Ota`) |
| `kopia-zapasowa` | a backup zip of the project and the server's data (it holds the Tuya keys — keep it private) |

By default the server mirrors the main screen (`--monitor 1`); `--virtual` creates a Parsec VDD virtual monitor, so
the panel becomes a separate Windows screen. `--uslugi` turns on the shared services (dial bridge and scanner page);
the choice is remembered.

### 4. Tuya plugs and camera (optional)

1. Create a cloud project at [iot.tuya.com](https://iot.tuya.com) and link your Tuya / Smart Life app account to it.
2. Copy `tuya.txt.przyklad` to `tuya.txt` and fill in the project's `access_id` and `access_secret`.
3. `py -3 -m pip install tinytuya`, then `py -3 tuya\urzadzenia.py` fetches the devices and their local keys into
   `tuya\urzadzenia.json` (later the **Szukaj nowych urządzeń** button on the server's page does the same).
4. The server starts `tuya\poller.py` by itself. For the camera screen put `ffmpeg.exe` into `tools\ffmpeg\`.
5. **UPS** (optional): a NUT server that sees the UPS (for example on an OpenWrt router with the UPS on its USB); copy
   `ups\ups.txt.przyklad` to `ups\ups.txt` and fill in its address, the UPS's name, the logins and `gniazdko` — the
   Tuya plug that feeds the UPS (its name in the app or its id). Put the same plug into `tuya.txt` as `ups_gniazdko`.
   The server starts `ups\ups.py` by itself.
6. **3D printer** (optional): `prusa_adres` in `tuya.txt` — the address of the prusa-wifi bridge the printer is
   plugged into (a separate program, not in this repository) — and `prusa_gniazdko`, the printer's plug.
7. **Mini camera** (optional): `mini_kamera_ip` in `tuya.txt`; the motion recording's settings are made on the first
   start in `Documents\Nagrania mini kamery\ustawienia kamery.txt`, with an explanation of every line.

`tuya.txt`, `ups\ups.txt` and `urzadzenia.json` hold the keys to your devices: all three are in `.gitignore`.

### 5. APRS screen (optional)

Needs [APRSBox for Windows](https://github.com/SP9TKN/APRSBox) on the same PC (with Direwolf for 2 m). Put its folder
into `tuya.txt` as `aprsbox_folder`. The server only reads: APRSBox's database (`data\aprsbox.db`), its map tiles and
APRS symbols, its `config\desktop.ini` (the map's track and RF-path settings) and the APRS journal's reports. The audio
comes from the sound card named in Direwolf's `direwolf.conf` (`ADEVICE`); the transmit lamp reads the DTR line through
Direwolf's own handle to its PTT port, without opening the port. Nothing is transmitted but a beacon, and that only
through APRSBox's own queue after two taps on the panel. The only things written to APRSBox are "read" marks: a
conversation opened on the panel (APRSBox's own `mark_conversation_read`) and a report read (`[journal]` in its
`config\desktop.ini`), both through the Python of APRSBox's `.venv`.

## Settings

<p align="center">
  <img src="docs/images/settings-dark.png" width="600" alt="The panel's settings screen, dark theme">
</p>
<p align="center">
  <img src="docs/images/server-settings-page.png" width="300" alt="The server's settings page">
  <img src="docs/images/panel-web-page.png" width="300" alt="The panel's own web page">
</p>
<p align="center"><sub>Top: the settings screen on the panel. Left: the server's page (port 7804) — the same rows and the
list of Tuya plugs (blurred). Right: the panel's own page — its status, then (after the server's section, not
repeated here) scaling, two-finger mode, backlight, Wi-Fi and the firmware update.</sub></p>

Every row of the panel's settings screen is also on the server's page `http://<server>:7804/` and on the panel's own
page `http://<panel IP>/` (which loads it from the server). Contrast, gamma and sharpening belong to the server;
backlight, scaling, two-finger mode and Wi-Fi to the panel.

| Row (Polish) | Range |
|---|---|
| Wygaszanie ekranu — screen off | never, 1–60 min |
| Sterowanie palcem — finger control | Windows touch / touchpad |
| Tryb ciemny — dark theme | the whole panel; the moon icon does the same |
| Wyostrzenie obrazu — sharpening | 0–60 |
| Statystyki na pasku — stats in the bar | off / on |
| Jasność / Kontrast / Gamma | 10–100 %, −32…+32, 0.50–2.00 (in software, through the picture's curve) |
| Dymek skanera — scanner bubble | off, 1–10 s |
| Orientacja ekranu — orientation | normal / 180° / portrait 90° |
| Cena prądu — electricity price | 0.30–2.50 zł per kWh |
| Pogoda: tryb ciemny — weather dark | the weather screen's own theme |
| Prąd: *plug* | hidden / position 1…N on the power screen |

## Ports

| Port | What |
|---|---|
| UDP 7797 | discovery (`WSMON?` / `WSMON!`) |
| TCP 7798 | control: settings, touches, frames when UDP is down |
| UDP 7799 / 7800 | pixels (server / panel) |
| TCP 7804 | the server's settings page and its API; `/ekran` — the panel in a browser |
| TCP 7807 | the UPS's page and its API (`ups\ups.py`) |
| UDP 127.0.0.1:7806 | `ups.py`'s lock and command channel |
| TCP 7793 | the scanner web page (with `--uslugi`) |
| 127.0.0.1:7792 | the Ulanzi dial bridge (with `--uslugi`) |
| UDP 127.0.0.1:7801 | the Tuya poller's lock and command channel |

## Diagnostics

| | |
|---|---|
| `http://<panel IP>/api/state` | the panel's state in JSON: connection, touch, zoom, UDP, film decoders, LCD jumps, RAM |
| `http://<panel IP>/api/screen.bmp` | what is on the panel right now (800×480 BMP) — all screenshots in this README come from it |
| `%LOCALAPPDATA%\ws-monitor-serwer\log.txt` | the server's log; `gauge.txt` is the live line (fps, kB/s, UDP losses, film) |
| `http://<server IP>:7804/api/diag/lupa0` (`lupa1`) | one radio's lupa as the server would draw it now (PNG) |
| `ws-monitor-serwer --selftest 30` | the codec on your own desktop, checked by an independent decoder |
| `ws-monitor-serwer --udpsim 8` | the UDP channel with losses, on a virtual clock |
| `ws-monitor-serwer --aprstest png [APRSBox folder]` | every tab of the APRS screen drawn into PNG files from APRSBox's data (read only, no beacon) |
| `py -3 tools\fake_panel.py --save test.png` | connects like a panel (when the real one is off) and saves what it would show |

## At the author's station

The project was made for one station (SP9TKN), so a few defaults come from its home network: the camera at
`192.168.0.46`, the weather pages at `http://192.168.0.25/gallery`, the panel at `192.168.0.234` in the measuring
tools. The scanner screen, the dial bridge and the SDR Oxide window watchdog assume SDR Oxide is installed; without the
devices their screens simply stay empty.

## Credits

* [LovyanGFX](https://github.com/lovyan03/LovyanGFX) (FreeBSD) — the top bar and the panel's own drawing;
  [JPEGDEC](https://github.com/bitbank2/JPEGDEC) (Apache 2.0) — the tile path's JPEG decoder;
  [esp_new_jpeg](https://github.com/espressif/esp-adf-libs/tree/master/esp_new_jpeg) (Espressif) — the film decoder.
* [Vortice.Windows](https://github.com/amerkoleci/Vortice.Windows) (MIT) — Direct3D 11 / DXGI for C#.
* [nomi-san/parsec-vdd](https://github.com/nomi-san/parsec-vdd) (MIT) — the virtual monitor driver and its interface.
* [tinytuya](https://github.com/jasonacox/tinytuya) (MIT) — the Tuya local protocol; [FFmpeg](https://ffmpeg.org) —
  the camera's RTSP stream.
* [CYD-Monitor](https://github.com/SP9TKN/cyd-monitor) — the server this one started from.
* The screenshots are the panel's own pictures (`/api/screen.bmp`); the names and readings of the smart plugs and a
  channel outside the amateur bands are blurred.

<!-- ecosystem:aprs:start -->

## Part of the SP9TKN APRS station

Five projects work together as one APRS station on a Windows PC with a Yaesu FT-290R II (2 m). Each part does one job and also works on its own.

| Project | Role |
|---|---|
| [ESP32 PTT trigger](https://github.com/SP9TKN/esp32-ptt-pc818) | keys the radio's PTT through a PC818 optocoupler (galvanic isolation), red/green TX/RX LEDs |
| [Audio PTT](https://github.com/SP9TKN/audio-ptt) | radio audio as a UZ7HO-style waterfall + PTT lamps, read-only |
| [APRSBox for Windows](https://github.com/SP9TKN/APRSBox) | the APRS application: iGate, digipeater, beacons, messages, map (Windows port of SQ9MDD's APRSBox) |
| [CYD-Monitor](https://github.com/SP9TKN/cyd-monitor) or [WS-Monitor](https://github.com/SP9TKN/waveshare-monitor) **← you are here** | an ESP32 display as a wireless monitor: the station screen over Wi-Fi, with touch — the 2.8" "Cheap Yellow Display" or the 7" Waveshare ESP32-S3 |
| [Direwolf — SP9TKN package](https://github.com/SP9TKN/direwolf) | sound-card modem / TNC (AFSK 1200): WB2OSZ's Direwolf 1.8.1 with a dark console window and the station configuration (PTT on DTR, KISS TCP for APRSBox) |

![The station at work: Audio PTT (top left), Direwolf (bottom left) and APRSBox with the map. Coordinates of other stations in the Direwolf window are blurred.](docs/images/aprs-station-desktop.jpg)
*The station at work: Audio PTT (top left), Direwolf (bottom left) and APRSBox with the map. Coordinates of other stations in the Direwolf window are blurred.*

```mermaid
flowchart LR
    RIG["Yaesu FT-290R II<br/>2 m transceiver"]
    SC["USB sound card"]
    PTT["ESP32 PTT trigger<br/>PC818 optocoupler"]
    NET(("APRS-IS"))
    PANEL["CYD-Monitor 2.8 in<br/>or WS-Monitor 7 in<br/>Wi-Fi, touch"]
    subgraph PC["Windows PC"]
        DW["Direwolf<br/>AFSK 1200 modem"]
        AB["APRSBox for Windows"]
        AP["Audio PTT"]
        SRV["CYD-Monitor or<br/>WS-Monitor server"]
    end
    RIG <-->|"audio"| SC
    SC <--> DW
    DW <-->|"KISS TCP"| AB
    AB <--> NET
    DW -->|"DTR"| PTT
    PTT -->|"PTT, isolated"| RIG
    SC -.->|"same audio"| AP
    DW -.->|"DTR state, read-only"| AP
    AB -.->|"screen"| SRV
    AP -.->|"screen"| SRV
    SRV -->|"Wi-Fi"| PANEL
```

**How it works**

1. **Receive.** Audio from the FT-290R II goes through a USB sound card to **Direwolf**, which decodes the AFSK 1200
   packets and hands them to **APRSBox** over KISS TCP. APRSBox stores them, draws them on the map, gates them to
   APRS-IS and digipeats them according to its routing rules.
2. **Transmit.** APRSBox queues a beacon, a message or a frame to digipeat and passes it to Direwolf over KISS.
   Direwolf raises **DTR** on the USB serial port of the **ESP32 PTT trigger** (`PTT COMx DTR`); the board closes the
   radio's PTT through the PC818 optocoupler and lights the red LED, and Direwolf plays the packet audio.
3. **Watch.** **Audio PTT** shows the same radio audio as a waterfall, with two lamps that follow the PTT line. It
   reads the DTR state from the port Direwolf holds, without opening the port, so it never gets in the way of
   transmitting.
4. **From any room.** **CYD-Monitor** or **WS-Monitor** mirrors the station desktop (APRSBox map, Audio PTT, Direwolf
   log) over Wi-Fi, with touch: to a 2.8" ESP32 "Cheap Yellow Display" or to a 7" Waveshare ESP32-S3 display. The same
   panel is also the display of the [SP9TKN SDR scanner](https://github.com/SP9TKN/waveshare-monitor#part-of-the-sp9tkn-sdr-scanner): CYD-Monitor jumps to the scanner page when SDR Oxide
   hears something, WS-Monitor shows a bubble with the channel.
5. **Unattended.** Watchdog scripts (in the APRSBox repository) restart any program that stops and put the windows
   back in place after the monitor sleeps; a virtual display keeps the desktop at 1920×1080 while the physical
   monitor is off.

<!-- ecosystem:aprs:end -->

<!-- ecosystem:sdr:start -->

## Part of the SP9TKN SDR scanner

SDR Oxide, WS-Monitor and an Ulanzi dial work together as one two-band scanner: SDR Oxide listens, the 7" panel and a web page show what it hears, and the dial controls it like the knob of a radio. Until 28 November 2026 the CYD-Monitor server and its 2.8" panel did this job; they still work on their own.

| Project | Role |
|---|---|
| [SDR Oxide — SP9TKN build](https://github.com/SP9TKN/sdroxide-brown) | the receiver: two SDRs (2 m and 70 cm) scanning memory channels; the patches add scanner control over rigctld, the audio after squelch over TCI and the I/Q buffer |
| [WS-Monitor](https://github.com/SP9TKN/waveshare-monitor) — server **← you are here** | reads SDR Oxide and drives the panel, the scanner web page and the dial |
| [WS-Monitor](https://github.com/SP9TKN/waveshare-monitor) — panel **← you are here** | Waveshare ESP32-S3 7" touch display: scanner screen with spectrum, waterfall, START / STOP / NEXT / MUTE and the I/Q buffer; a bubble with the channel on every transmission, on every screen but settings |
| [Ulanzi plugin](https://github.com/SP9TKN/cyd-monitor/tree/main/ulanzi-plugin) | Ulanzi Studio plugin for the D100H dial: tuning, radio select, scan, memories, filter width, zoom |
| [CYD-Monitor](https://github.com/SP9TKN/cyd-monitor) | the earlier 2.8" ESP32 "Cheap Yellow Display" panel and its server, which did the same until 28 November 2026 |

![The scanner's web page: both SDR Oxide radios with spectrum, waterfall and the channel list.](docs/images/web-scanner-desktop.png)
*The scanner's web page, served by the WS-Monitor server (before 28 November 2026 by CYD-Monitor): both SDR Oxide radios with spectrum, waterfall and the channel list.*

```mermaid
flowchart LR
    S1["SDR receiver<br/>2 m"]
    S2["SDR receiver<br/>70 cm"]
    DIAL["Ulanzi D100H dial"]
    WS["WS-Monitor panel<br/>7 in, scanner screen"]
    WEB["web page<br/>phone / PC"]
    subgraph PC["Windows PC"]
        OX["SDR Oxide<br/>SP9TKN build"]
        SRV["WS-Monitor server"]
        ST["Ulanzi Studio<br/>+ SDR Oxide plugin"]
    end
    S1 --> OX
    S2 --> OX
    OX <-->|"rigctld: state, commands"| SRV
    OX -->|"TCI: I/Q, audio"| SRV
    SRV <-->|"Wi-Fi"| WS
    SRV <-->|"HTTP"| WEB
    DIAL -->|"USB"| ST
    ST -->|"HTTP"| SRV
```

**How it works**

1. **SDR Oxide** runs two receivers, *SDR 2M* and *SDR 70CM*, each scanning its own memory channels. Each radio has a
   built-in Hamlib **rigctld** server and a **TCI** server on localhost. The SP9TKN patches add what a remote scanner
   needs: start / stop / next, memory recall, skipping channels, squelch and filter width over rigctld, the audio
   after squelch over TCI, and an I/Q buffer that keeps the last transmissions for replay.
2. The **WS-Monitor server** asks rigctld several times a second for the frequency and the level. A frequency that
   stays put with the level above squelch is a transmission: the **7" panel** shows a bubble with the radio, the
   channel name from SDR Oxide's memories and the frequency, on every screen but settings. Its scanner screen has both
   radios with spectrum and waterfall, START / STOP / NEXT / MUTE, and the I/Q buffer with a coloured timeline of the
   transmissions.
3. The same server serves a **web page** for a phone or a PC on the home network: both radios with spectrum and
   waterfall from the TCI I/Q stream, the channel list, scanner controls and the scanner audio in the browser, also
   in the background on Android.
4. The **Ulanzi D100H dial** sends every button and knob event through the plugin as an HTTP request to the server.
   With SDR Oxide in front, the knob tunes the selected radio and the buttons pick the radio, start and stop the
   scan, step through the memories and change the filter width; with any other window in front, the same controls
   are media keys and the Windows volume.
5. Between transmissions the panel mirrors the PC desktop; at the author's station that is the
   [SP9TKN APRS station](https://github.com/SP9TKN/cyd-monitor#part-of-the-sp9tkn-aprs-station).

<!-- ecosystem:sdr:end -->

## License

[GPL-3.0](LICENSE) © 2026 SP9TKN.

As an additional permission under section 7 of the GNU GPL version 3, you may link this program with Espressif's
**esp_new_jpeg** library (ESPRESSIF MIT licence, `firmware/libraries/esp_new_jpeg`) and with the binary components of
ESP-IDF / arduino-esp32, and convey the result, without those components' code being covered by the GPL. The
third-party libraries keep their own licences; LovyanGFX, JPEGDEC, arduino-cli and FFmpeg are not part of this
repository.

**Tools:** developed with [Claude Code](https://claude.com/claude-code) (Anthropic) — AI assistant used for coding,
testing and documentation.
