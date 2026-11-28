// Build-time tunables. Everything a user is expected to change during normal operation lives
// in the settings web page instead (see startSettingsWeb in the .ino) and is persisted to NVS.
#pragma once

// ---- RGB panel (ST7262, 800x480) ----------------------------------------------------------
// Pixel clock. Waveshare's own examples run this panel at 16 MHz, which refreshes it at about
// 39 Hz (820 x 500 clocks per frame). Every frame is also a full read of the 768 KB frame
// buffer out of PSRAM, so a higher clock costs PSRAM bandwidth that WiFi and decoding share.
// 27.11: 20.5 MHz (50 Hz, so a 25 fps film gets two refreshes a frame) was tried: 49 LCD jumps in
// 29 s and fewer film frames - the PSRAM cannot feed it. Stays at 16 MHz.
#ifndef WS_PCLK_HZ
#define WS_PCLK_HZ 16000000
#endif

// Which PCLK edge the panel samples on. Waveshare's FAQ for this board: a reddish, noisy
// picture means this has to be 1. Selected by build-firmware.ps1 -PclkPos (sets 0).
#ifndef WS_PCLK_ACTIVE_NEG
#define WS_PCLK_ACTIVE_NEG 1
#endif

// Lines per bounce buffer. The driver keeps two of these in internal RAM and refills them from
// the PSRAM frame buffer in an interrupt, so the LCD never waits on PSRAM directly (that is
// what makes a picture drift sideways under WiFi load). 10 lines is Waveshare's value; it
// must divide 480.
#ifndef WS_BOUNCE_LINES
#define WS_BOUNCE_LINES 10
#endif

// ---- Touch (GT911) --------------------------------------------------------------------------
// Should the controller report its axes swapped or mirrored against the picture on some unit.
// Waveshare's board definition uses none of them for this panel.
#ifndef WS_TOUCH_SWAP_XY
#define WS_TOUCH_SWAP_XY 0
#endif
#ifndef WS_TOUCH_MIRROR_X
#define WS_TOUCH_MIRROR_X 0
#endif
#ifndef WS_TOUCH_MIRROR_Y
#define WS_TOUCH_MIRROR_Y 0
#endif

// Poll interval for the GT911, ms. It produces a new report about every 10 ms while touched.
#define WS_TOUCH_POLL_MS 10

// One finger only becomes a touch in Windows after this long, or as soon as it moves, so that
// the first finger of a two-finger zoom does not click on whatever it landed on.
#define WS_TOUCH_HOLD_MS 90
#define WS_TOUCH_SLOP_PX 10

// ---- Pipeline ---------------------------------------------------------------------------------
// Staging buffers between the network task and the drawing task on the TCP path. They live in
// PSRAM (each is MAX_STRIP_BYTES, 25 KB); the UDP path, which is the normal one, does not use them.
#define WS_STRIP_BUFFERS 4

#define WS_SERIAL_BAUD 115200

// Diagnostics: 1 leaves the settings web server out entirely. Selected by build-firmware.ps1 -NoWeb.
#ifndef WS_NO_WEB
#define WS_NO_WEB 0
#endif

// Leaves the protocol-v5 UDP data plane out entirely (pixels only over TCP). -NoUdp.
#ifndef WS_NO_UDP
#define WS_NO_UDP 0
#endif

// Firmware update over WiFi from the settings page (POST /update). -NoOta leaves it out.
#ifndef WS_OTA
#define WS_OTA 1
#endif
