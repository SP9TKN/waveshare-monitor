// Wire format shared between the Windows server (server/waveshare-monitor, C#, Protocol.cs) and
// this firmware. It is the CYD monitor's protocol (v4 over TCP, v5 pixels over UDP) with a
// bigger canvas and two new device->server messages for touch, so both sides must change
// together. Scalar integers are little-endian; colours are big-endian RGB565 (see below).
#pragma once
#include <stdint.h>

// Colour byte order: every 16-bit colour on the wire is big-endian RGB565. On the CYD that was
// the SPI panel's own order; here the RGB data lines are wired up byte-swapped (board.h), so
// the frame buffer holds the same order and a strip is copied into it without touching a pixel.

#define PROTO_VERSION 4
// Ten above the CYD monitor's 7788, so both servers can run on one PC: discovery on 7797,
// the session on 7798, the server's UDP port 7799 and the panel's 7800.
#define PROTO_PORT    7798

// The canvas the server streams: the whole width of the 800x480 panel, minus the 32 rows at
// the bottom that are the panel's own bar (scanner button, status). 800x448 is within 0.5% of
// 16:9, so a 1920x1080 desktop fits it with a 2 px border instead of black bars.
#define WS_W 800
#define WS_H 448

#define TILE_W 16
#define TILE_H 16
#define TILES_X (WS_W / TILE_W)   // 50
#define TILES_Y (WS_H / TILE_H)   // 28

#define MAX_STRIP_PX    (WS_W * TILE_H)
#define MAX_STRIP_BYTES (MAX_STRIP_PX * 2)

// ---------------------------------------------------------------- device -> server
#define MSG_HELLO 0x01  // u8 proto, u16 w, u16 h, u32 heapFree, u8 resetReason
#define MSG_ACK   0x02  // u32 seq, u16 blitMs, u16 fps10
#define MSG_TOUCH 0x03  // CYD single touch; never sent by this panel
#define MSG_OPT   0x04  // u8 key, i16 value
#define MSG_PING  0x05
#define MSG_DIAG  0x06  // u8 wifiReason, u32 downtimeMs
#define MSG_UDPHELLO 0x07  // u16 udpPort; only in answer to a CONFIG with CONFIG_FLAG_UDP
#define MSG_SCANCMD 0x08   // u8 cmd (SCAN_CMD_*)
// u8 flags (TOUCHES_*), u8 n, then n x { u8 id, u16 x, u16 y }: every contact that is down
// *for Windows* right now, in canvas pixels. Ids are 0..TOUCH_MAX-1 and stay the same for as
// long as a finger stays down. A contact missing from a set has been lifted - or cancelled,
// with TOUCHES_CANCEL, which must not click. Sent on every change and at least every 50 ms
// while anything is down; the empty set is sent again a moment after the last lift, because
// the uplink queue drops rather than blocks when it is full. Only sent to a server whose
// CONFIG carried CONFIG_FLAG_TOUCH.
#define MSG_TOUCHES 0x09
// u8 phase (VIEW_*), u16 cx, u16 cy, u16 dist: a two-finger gesture on the panel, which zooms
// and pans the mirrored picture. cx/cy is the midpoint of the two fingers, dist the distance
// between them, both in canvas pixels. Same condition as MSG_TOUCHES.
#define MSG_VIEW 0x0A

// ---------------------------------------------------------------- server -> device
#define MSG_CONFIG 0x81  // u16 srcW, u16 srcH, u8 tileW, u8 tileH, u8 flags
#define MSG_FRAME  0x82  // u32 seq, u16 stripCount, u32 payloadBytes, strips[]
#define MSG_OPTACK 0x83  // u8 key, i16 value
#define MSG_TEXT   0x84  // u16 len, utf8[len]
#define MSG_JPEGTABLES 0x85  // u16 len, bytes[len]
#define MSG_TRANSPORT 0x86   // u8 mode, u16 session, u16 serverUdpPort
#define MSG_SCAN 0x87        // u8 flags, SCAN_RADIOS x SCAN_REC_BYTES
#define MSG_SCANPOP 0x88     // u8 open
#define MSG_FILMTABLES 0x89  // u16 len, bytes[len]: the FILM bands' own JPEG tables (after OPT_FILM)
#define MSG_WFLINE 0x8A      // u16 x, u16 y, u16 w, u16 h, w px RGB565 BE: a new top row of a waterfall the panel scrolls

#define CONFIG_FLAG_UDP   0x01   // the server can carry pixels over UDP
#define CONFIG_FLAG_TOUCH 0x02   // the server injects MSG_TOUCHES into Windows and takes MSG_VIEW

#define TOUCH_MAX      5
#define TOUCHES_CANCEL 0x01

#define VIEW_BEGIN  0
#define VIEW_UPDATE 1
#define VIEW_END    2
#define VIEW_RESET  3   // back to the whole desktop

#define SCAN_RADIOS     2
#define SCAN_NAME_BYTES 32
#define SCAN_FREQ_BYTES 16
#define SCAN_REC_BYTES  (1 + 2 + SCAN_NAME_BYTES + SCAN_FREQ_BYTES)
#define SCAN_OFFLINE 0
#define SCAN_RUNNING 1
#define SCAN_HOLD    2

#define SCAN_FLAG_MUTED      0x01
#define SCAN_FLAG_RADIO0_OFF 0x02

#define SCAN_CMD_START 1
#define SCAN_CMD_STOP  2
#define SCAN_CMD_NEXT  3
#define SCAN_CMD_MUTE  4
#define SCAN_CMD_SOUND 5   // plus the radio

// ---------------------------------------------------------------- UDP data plane
#define UDP_DEVICE_PORT (PROTO_PORT + 2)

#define DG_DATA 0xD1
#define DG_ACK  0xD2
#define DG_FLAG_REPAINT   0x01
#define DG_FLAG_FRAME_END 0x02
#define DG_FLAG_FILM_HALF 0x04   // FILM: the band's scan is tw*8 x th*8 px, doubled on the panel
// DATA: u8 type, u8 flags, u16 session, u32 seq, u8 rectCount, rects[]
//   rect: u8 tx, u8 ty, u8 tw, u8 mode, u16 len, payload[len]
// ACK:  u8 type, u8 flags, u16 session, u32 highest, u32 bitmap, u16 fps10, u16 blitMs,
//       u8 freeSlots, u8 rxDrops
#define DG_HDR_BYTES      9
#define DG_RECT_HDR_BYTES 6
#define DG_MAX_BYTES      1400
#define DG_ACK_BYTES      18
#define DG_SLOTS          16
// Widest rectangle this panel accepts, in tiles. The server sends at most 10.
#define DG_MAX_RECT_TILES 32

// FILM: one fragment of a film band - a standalone 4:2:0 JPEG scan (tables from MSG_FILMTABLES,
// header assembled by the panel) covering tw x th tiles of the film rectangle. Same seq space,
// acknowledgement and pacing as DATA, but never resent: the next film frame replaces a lost band.
//   u8 type, u8 flags, u16 session, u32 seq, u16 filmFrame, u8 band, u8 frag, u8 fragCount,
//   u8 tx, u8 ty, u8 tw, u8 th, u16 scanLen, u16 frameBands (bit = band of this film frame; the
//   panel draws a frame's bands together), payload (bytes frag*FILM_FRAG_BYTES.. of the scan)
#define DG_FILM           0xD3
#define FILM_HDR_BYTES    21
#define FILM_FRAG_BYTES   1376
#define FILM_MAX_BANDS    16
#define FILM_MAX_FRAGS    24                       // scan of one band at most 24 x 1376 B
#define FILM_SCAN_MAX     (FILM_MAX_FRAGS * FILM_FRAG_BYTES)
#define FILM_BAND_H_TILES 4                        // 64 px
#define FILM_MAX_W_TILES  25                       // 400 px: wider rectangles are split into columns

#define OPT_BRIGHTNESS 1  // device-side: backlight, here only on (>0) or off
#define OPT_CONTRAST   2
#define OPT_GAMMA      3
#define OPT_SCALE_MODE 4
#define OPT_SRC_RES    5
#define OPT_DITHER     6
#define OPT_PAUSE      7
#define OPT_REFRESH    8
#define OPT_STATS      9
#define OPT_SHARPEN   10
#define OPT_SCANNER   11
#define OPT_ZOOM      12  // server -> device only, in MSG_OPTACK: zoom of the mirrored view x100
#define OPT_TOUCH_MODE 13 // 0: fingers are Windows touch; 1: the glass is a touchpad for the mouse
#define OPT_FILM      14  // device -> server, in the hello: 1 = takes FILM datagrams, keeps MSG_FILMTABLES
#define OPT_ROTATE    20  // server -> device (OPTACK): 0 normal, 1 upside down (bar on the bottom rows drawn turned, touch turned), 2 portrait 90 deg clockwise (icons turned, picture turned by the server)
#define OPT_MUTEALL   19  // device -> server: 1 = switch all sound (the PC's card) off/on; server -> device (OPTACK): muted (1) / not (0)
#define OPT_AUTOOFF   18  // server -> device (OPTACK): backlight out after this many minutes without a touch, 0 = never
#define OPT_DARK      17  // device -> server: 1 = switch dark mode; server -> device (OPTACK): dark mode on (1) / off (0)
#define OPT_SCREEN    16  // device -> server: the screen on show: 0 monitor, 1 scanner, 2 weather, 3 power, 4 settings
#define OPT_VIEWMODE  15  // server -> device only, in MSG_OPTACK: 1 = copy of the active window, 0 = whole monitor

#define ENC_SOLID 0
#define ENC_RAW   1
#define ENC_RLE   2
#define ENC_PAL1  3
#define ENC_PAL4  4
#define ENC_JPEG  5

#define JPEG_HDR_RESERVE 640
#define JPEG_MAX_SCAN    (MAX_STRIP_BYTES - JPEG_HDR_RESERVE - 2)

#define STRIP_HDR_BYTES 13
