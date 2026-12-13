// Waveshare ESP32-S3-Touch-LCD-7 as a wireless Windows monitor with touch - device side.
//
// A port of the CYD monitor firmware (cyd-monitor, firmware/cyd-monitor) to an 800x480 RGB
// panel with a five-point capacitive touch screen. The network side - protocol v4 over TCP,
// pixels over UDP (v5), the scanner page - is the CYD's, line for line where it could be.
// What is different, and why:
//
//  * Pixels. The RGB panel scans a frame buffer in PSRAM on its own (esp_lcd RGB driver with
//    bounce buffers), so there is no SPI and no DMA push: a strip is decoded and its rows are
//    copied into the frame buffer, and the panel shows them on its next refresh. The data
//    lines are crossed over (board.h), so that buffer holds big-endian RGB565 - the protocol's
//    own colour order - and nothing is ever byte-swapped.
//  * Touch goes to Windows. One finger is a real touch on the PC (tap = click, hold = right
//    click, drag); two fingers zoom and pan the mirrored picture, which is what makes a
//    1920x1080 desktop usable at 800x448. A setting sends two fingers to Windows instead.
//  * The mirror is 800x448. The 32 rows under it are this panel's own bar: SKANER opens the
//    scanner page, CALY EKRAN undoes any zoom, and the middle shows the link state.
//
// Tasks: netTask and udpRxTask on core 0 next to WiFi; drawTask (the only writer of the frame
// buffer once setup() is done) and touchTask on core 1, which also takes the LCD's
// bounce-buffer interrupt.

#include <WiFi.h>
#include <WiFiUdp.h>
#include <WebServer.h>
#include <DNSServer.h>
#include <esp_heap_caps.h>
#include <esp_system.h>
#include <esp_sleep.h>
#include <lwip/sockets.h>
#include <JPEGDEC.h>
#include <new>
#include "esp_jpeg_dec.h"   // esp_new_jpeg (Espressif, prebuilt): film bands and /api/jpegbench
#include "film.h"
#include "wfcodes.h"

#define LGFX_USE_V1
#include <LovyanGFX.hpp>

#include "config.h"
#include "protocol.h"
#include "settings.h"
#include "board.h"

#if WS_OTA
#include <esp_ota_ops.h>
#endif

Settings g_set;

// The bar is drawn at the top of the screen (27.11, user): the mirrored picture - with the
// Windows taskbar at its bottom - then ends at the bottom edge, as on a monitor. MIRROR_Y is
// the first screen row of the mirror; touch logic keeps mirror rows 0..WS_H-1.
#define MIRROR_Y (LCD_H - WS_H)

// Where the mirror and the bar really are in the frame buffers: the bar on the top rows, or - the
// panel standing upside down (OPT_ROTATE, 27.11) - on the bottom rows, drawn turned (gfx
// rotation 2) so the user sees it on top. MIRROR_Y stays the user's view (gfx, touch).
static volatile int  g_mirrorPhys = MIRROR_Y;
static volatile int  g_barPhys = 0;
static volatile uint8_t g_rotWant = 0;     // OPTACK OPT_ROTATE (0 normal, 1 upside down, 2 portrait), applied by drawTask
static uint8_t g_rotNow = 0;
// Portrait (the panel turned 90 degrees clockwise, 27.11): the layout stays - the bar on the top
// rows is the user's right side, its icons drawn turned, no figures; the server sends the picture
// turned; touch goes as it comes (the server turns it back).
static volatile bool g_rot90 = false;
static LGFX_Sprite g_iconSpr;               // portrait: an icon drawn upright here, then turned onto the bar

// The frame buffer (LCD_W x LCD_H, big-endian RGB565, PSRAM) and LovyanGFX drawing over it.
// After setup() only drawTask writes to either.
static uint16_t*  g_fb = nullptr;
static LGFX_Sprite gfx;
static bool       g_touchOk = false;

struct LinkStats {
  volatile uint32_t framesDrawn;
  volatile uint32_t bytesIn;
  volatile uint16_t fps10;
  volatile uint16_t kbps;
  volatile uint16_t blitMs;
  volatile int8_t   rssi;
  volatile bool     connected;
};
static LinkStats g_stats;

struct ScanRadio {
  uint8_t state;
  int16_t dbm;
  char    name[SCAN_NAME_BYTES + 1];
  char    freq[SCAN_FREQ_BYTES + 1];
};

// A touch on the panel's own controls, from touchTask to drawTask.
enum : uint8_t { UI_DOWN = 0, UI_UP = 1 };
struct UiEvt { uint8_t kind; uint8_t scan; uint16_t x, y; };

// One finger as touchTask tracks it (slot = the id it has towards Windows).
struct Contact { bool on; uint8_t tid; uint16_t x, y; };

// These have to come before the first function: the Arduino build puts its generated
// prototypes there, and some of them take these types.

// drawTask only: decodes ENC_JPEG strips. Static because its state is ~17 KB.
static JPEGDEC jpegDec;
static int jpegNoDraw(JPEGDRAW*) { return 1; }

static WiFiClient client;
static QueueHandle_t freeQ;       // indices of TCP staging buffers not in use
static QueueHandle_t drawQ;       // work for drawTask, in order
static uint8_t*      pool[WS_STRIP_BUFFERS];   // PSRAM
static uint8_t*      scratch;                  // compressed payload of a TCP strip, PSRAM
// Decode output on its way into the frame buffer: one strip, internal RAM, 16-byte aligned
// (JPEGDEC's ESP32-S3 SIMD code writes in 16-byte units).
static uint16_t*     g_stage;

#define JOB_STRIP     0
#define JOB_FRAME_END 1
#define JOB_JPEG      2
#define JOB_DGRAM     3
#define JOB_UFRAME_END 4   // a FILM datagram closed the frame (x is its session)

struct StripJob {
  uint16_t x, y, w, h;   // JOB_DGRAM: x is the session the datagram belongs to
  uint8_t  kind;
  int8_t   slot;
  uint32_t seq;
  uint16_t off, len;
};

// Waterfalls the panel scrolls itself (MSG_WFLINE): while their rows keep coming, the tiles do not
// paint over them - the server's own picture is black there.
struct WfRect { uint16_t x, y, w, h; uint32_t lastMs; };
#define WF_SLOTS 6   // the waterfalls and (3.12) spectrum lines the panel draws itself: cards 2 + 2, lupa 1 + 1
static WfRect g_wf[WF_SLOTS] = {};
// Coded waterfalls (3.12, see wcSlot): one byte per pixel, drawn through the server's colour table.
#define WC_SLOTS 6   // the two cards and the lupa of each radio; the APRS screen's two (13.12)
static WfCodes g_wc[WC_SLOTS] = {};   // (the type: wfcodes.h)
// Scratch rows of the network task for the coded waterfalls (one task: shared, internal RAM is short).
static uint16_t g_wcRgb[WS_W];
static uint8_t  g_wcCodes[WS_W];   // the two cards and the lupa
static uint8_t g_wcNext = 0;
// wfForget's count (any task): the scanner's overlay goes with the rectangles (ovCheck, the net task, 4.12).
static volatile uint32_t g_ovForget = 0;
// The count when the net task began the server message it is handling (5.12, user: switching to the weather screen
// sometimes left patches of the scanner's waterfall there for minutes). The screen changes in another task, which
// forgets the rectangles; a row being drawn at that moment then made its rectangle live again (wfNote), the weather
// picture's tiles there were kept out for 3 s, and the server, which had sent them, did not send them again. What a
// message would draw after a forget is neither drawn nor kept as the panel's own (wfGone).
static uint32_t g_wfGen = 0;
static inline bool wfGone() { return g_wfGen != g_ovForget; }
static void wfNote(uint16_t x, uint16_t y, uint16_t w, uint16_t h) {
  if (wfGone()) return;   // a new screen, layout or session meanwhile: the tiles paint there
  // Its own slot when it has one, else the one left longest.
  uint32_t now = millis();
  int k = -1;
  for (int i = 0; i < WF_SLOTS && k < 0; i++) if (g_wf[i].lastMs && g_wf[i].x == x && g_wf[i].y == y) k = i;
  if (k < 0) {
    k = 0;
    for (int i = 1; i < WF_SLOTS; i++) if (now - g_wf[i].lastMs > now - g_wf[k].lastMs || !g_wf[i].lastMs) { k = i; if (!g_wf[i].lastMs) break; }
  }
  g_wf[k] = { x, y, w, h, now };
}
static void specInvalidate();
// Every panel-drawn rectangle forgotten: the tiles paint there again (a new layout, screen or session).
static void wfForget() {
  for (int i = 0; i < WF_SLOTS; i++) g_wf[i].lastMs = 0;
  specInvalidate();
  g_ovForget = g_ovForget + 1;
}
// A waterfall at (x, y) is being drawn (a row came less than 3 s ago).
static bool wfLive(uint16_t x, uint16_t y) {
  uint32_t now = millis();
  for (int k = 0; k < WF_SLOTS; k++)
    if (g_wf[k].lastMs && g_wf[k].x == x && g_wf[k].y == y && now - g_wf[k].lastMs < 3000) return true;
  return false;
}
// True when tile (tx, ty) lies in a waterfall whose last row came less than 3 s ago.
static bool wfTile(int tx, int ty) {
  int px = tx * 16 + 8, py = ty * 16 + 8;
  uint32_t now = millis();
  for (int k = 0; k < WF_SLOTS; k++) {
    const WfRect& r = g_wf[k];
    if (r.lastMs && now - r.lastMs < 3000 && px >= r.x && px < r.x + r.w && py >= r.y && py < r.y + r.h) return true;
  }
  return false;
}

static uint8_t  g_jpgTables[JPEG_HDR_RESERVE - 2 - 19 - 14];
static uint16_t g_jpgTablesLen = 0;
// The film bands' own tables (MSG_FILMTABLES): they are coded at a quality of their own, and
// decoded with the tiles' tables they came out at half the contrast (27.11, the grey veil).
static uint8_t  g_filmTables[sizeof(g_jpgTables)];
static volatile uint16_t g_filmTablesLen = 0;
static volatile bool g_filmReady = false;   // film buffers and decoders are up (setup)

#if !WS_NO_UDP
static uint8_t*          dgRing;
static QueueHandle_t     dgFreeQ;
static int               udpSock = -1;
static uint32_t          tileSeq[TILES_X * TILES_Y];
static volatile bool     g_tileSeqReset = false;
static volatile bool     g_udpReady = false;
static volatile uint16_t g_udpSession = 0;
static volatile uint32_t g_udpServerIp = 0;
static volatile uint16_t g_udpServerPort = 0;
static volatile uint32_t g_rxDgrams = 0, g_rxDrops = 0, g_rxStale = 0, g_rxMaxGapMs = 0;
static volatile uint32_t g_rxOtherScreen = 0;   // datagrams dropped, drawn for the screen just left (DG_FLAG_SCREEN, 13.12)
// Frame buffer writes from more than one core (drawTask and the two film decoders): whoever
// checks tileSeq, blits and updates tileSeq holds this, so the newer datagram always wins.
static SemaphoreHandle_t g_fbLock;
static bool filmCollect(const uint8_t* rx, int n, uint32_t seq);
#endif

static volatile bool g_showServerText = false;
static volatile uint8_t g_lastWifiReason = 0;
static const uint8_t REASON_SHORT_SESSIONS = 250;
static const uint8_t REASON_LINK_DROP = 251;
static const uint8_t REASON_WIFI_REJOIN = 252;    // value: ms without the server until it was found again
static const uint8_t REASON_SELF_RESTART = 253;   // value: ms without the server before the panel restarted

// Self-healing when the server cannot be reached although WiFi says "connected" (30.11.2026: the
// panel searched for 6 minutes, neither the last address nor the broadcast got through, until it
// was power-cycled). After 30 s without the server the panel rejoins WiFi (again every minute),
// after 3 minutes it restarts itself; netTask.
static const uint32_t REJOIN_AFTER_MS  = 30000;
static const uint32_t REJOIN_EVERY_MS  = 60000;
static const uint32_t RESTART_AFTER_MS = 180000;
static volatile uint32_t g_wifiRejoins = 0;     // this boot
static volatile uint32_t g_noServerSince = 0;   // millis() since there is no session; 0 = connected
// Kept across a software restart (not across a power cut): why the panel restarted itself.
static RTC_NOINIT_ATTR uint32_t s_rtcMagic;
static RTC_NOINIT_ATTR uint32_t s_rtcSelfRestartMs;
static RTC_NOINIT_ATTR uint32_t s_rtcRejoins;
static const uint32_t RTC_MAGIC = 0x57534D31;   // "WSM1"
static uint32_t g_prevSelfRestartMs = 0, g_prevRejoins = 0;

// Power dips (1.12.2026). On its battery (1000 mAh, boosted to 5 V by the CS8501) the panel hung with a
// black screen when USB was unplugged and came back only on USB, reporting a brownout: the cell could
// not carry the moment of the switch plus the start's peaks (backlight, WiFi calibration). Now:
//  * a start after a brownout first sleeps with everything off - 3, 6, 12, 24 s, then 30 s for every
//    further dip in a row - so the cell and the converter recover instead of being pulled down again
//    straight away (the black-screen loop), then starts gently: pauses between the panel, the backlight
//    and WiFi, WiFi at 13 dBm until the first server session;
//  * WiFi never transmits above 17 dBm (the default was ~20), which trims the biggest current peaks;
//  * the number of dips in a row and the start stage each one cut are kept in RTC memory, reported to
//    the server (diag 254) and in /api/state.
static const uint8_t REASON_BROWNOUTS = 254;   // value: streak | stage << 8 | waited s << 16
enum : uint8_t { BOOT_START = 1, BOOT_LCD = 2, BOOT_LIGHT = 3, BOOT_WIFI = 4, BOOT_WIFI_UP = 5, BOOT_SERVER = 6 };
static RTC_NOINIT_ATTR uint32_t s_rtcPwrMagic;
static RTC_NOINIT_ATTR uint32_t s_rtcBrownStreak;   // brownout starts in a row, cleared at the first server session
static RTC_NOINIT_ATTR uint32_t s_rtcStage;         // how far the current start has got (BOOT_*)
static RTC_NOINIT_ATTR uint32_t s_rtcBrownStage;    // the stage the last brownout cut
static RTC_NOINIT_ATTR uint32_t s_rtcBrownWaitS;    // seconds slept before the current start
static const uint32_t PWR_MAGIC = 0x50575231;       // "PWR1"
static uint32_t g_brownStreak = 0, g_brownStage = 0, g_brownWaitS = 0;   // as found at this start
static bool g_gentle = false;                       // this start follows a brownout
static const wifi_power_t WIFI_TX_NORMAL = WIFI_POWER_20dBm;   // 17 dBm 01.12-03.12 (battery hang); back to full for the link
static const wifi_power_t WIFI_TX_GENTLE = WIFI_POWER_13dBm;
static wifi_power_t g_txPower = WIFI_TX_NORMAL;     // GENTLE after a dip, until the first server session

static void bootStage(uint8_t s) { s_rtcPwrMagic = PWR_MAGIC; s_rtcStage = s; }
static const char* bootStageText(uint32_t s) {
  switch (s) {
    case BOOT_START:   return "start";
    case BOOT_LCD:     return "ekran";
    case BOOT_LIGHT:   return "podswietlenie";
    case BOOT_WIFI:    return "start WiFi";
    case BOOT_WIFI_UP: return "WiFi polaczone";
    case BOOT_SERVER:  return "praca z serwerem";
    default:           return "nieznany";
  }
}
static char          g_serverTextL1[129] = {0};
static char          g_serverTextL2[129] = {0};

static volatile bool g_restartPending = false;
static char          g_restartMsg[64] = {0};
static volatile bool g_otaActive = false;

// The scanner page, as on the CYD: flipped through g_scanToggle, only ever by drawTask.
static volatile bool     g_scanMode = false;
static volatile bool     g_scanToggle = false;
static volatile bool     g_scanAuto = false;    // opened by itself for a transmission
static volatile uint8_t  g_scanFlags = 0;
static ScanRadio         g_scanIn[SCAN_RADIOS];
static portMUX_TYPE      g_scanMux = portMUX_INITIALIZER_UNLOCKED;
static volatile uint32_t g_scanRxMs = 0;
static volatile uint16_t g_touchX = 0, g_touchY = 0;   // last press, for /api/state
static char              g_serverIp[16] = {0};
static char              g_ipStr[16] = {0};

// Touch, between touchTask and the rest.
static volatile bool     g_serverTouch = false;  // this session's CONFIG offered touch injection
static volatile bool     g_touchBusy = false;    // fingers on the mirror right now (a popup waits)
static volatile uint16_t g_zoom100 = 100;        // the mirrored view's zoom, from OPTACK OPT_ZOOM
static volatile bool     g_barDirty = true;      // the bottom bar's text needs a repaint
static volatile bool     g_viewWindow = false;   // OPTACK OPT_VIEWMODE: the server shows a copy of the active window
static volatile bool     g_barBtnDirty = false;  // the right button's label changed
static volatile bool     g_barDarkDirty = false; // the moon's highlight changed
static volatile bool     g_dark = true;          // dark mode of the whole panel, as the server confirms it (OPT_DARK)
static volatile bool     g_muteAll = false;      // all sound off (the PC's card), as the server confirms it (OPT_MUTEALL)
static volatile bool     g_barMuteDirty = false; // the loudspeaker icon changed
static volatile bool     g_barRepaint = false;   // the bar's colours changed (brightness / contrast / gamma)
static volatile int16_t  g_brightPct = 100;      // OPTACK OPT_BRIGHTNESS: the picture's brightness in % (the bar follows it)
static volatile uint32_t g_setDirtyMs = 0;       // a setting changed from the server: kept (NVS) 3 s after the last change
static volatile uint16_t g_autoOffMin = 0;       // OPT_AUTOOFF: backlight out after this long without a touch
static volatile uint32_t g_lastTouchMs = 0;      // the last finger on the glass
static volatile bool     g_screenOff = false;    // the power icon (or auto-off) put the backlight out; a touch wakes it
static uint8_t           g_screen = 0;           // the screen on show (OPT_SCREEN; the top bar picks it)
// Between a screen change and the server's mark for it (MSG_OPTACK OPT_SCREEN, sent ahead of the new screen's waterfall
// messages, 13.12) the waterfall rows, spectrum lines and bubbles that come are the screen before's, still on the way -
// seconds of them on a busy link, drawn on the APRS screen and keeping its tiles out ("zawias"): not drawn (wfScreen).
// Only with a server that sends the marks (one came this session), and at most 3 s.
static volatile bool     g_wfWait = false;
static volatile bool     g_screenMarks = false;
static volatile uint32_t g_wfWaitFrom = 0;
static volatile uint32_t g_wfWaitMaxMs = 0;      // the longest wait for a mark, for /api/state
static volatile uint32_t g_touchesSent = 0;      // MSG_TOUCHES and MSG_VIEW sent, for /api/state

static QueueHandle_t uiQ;

// Diagnostics (POST /api/set key=dbg value=mask, not saved): switches parts of the firmware off
// to find what holds up the LCD's interrupt. 1 = no server search, 2 = no touch polling,
// 4 = no CPU-load sampling, 8 = no bottom bar redraw, 16 = WiFi off for 60 s (then back on).
static volatile uint32_t g_dbg = 0;

static void splash(const char* l1, const char* l2, const char* l3, uint8_t l2Size);

// ---------------------------------------------------------------- uplink
//
// Only netTask touches the socket; everybody else queues a message here and netTask writes it
// between reads (see the long note in the CYD firmware on why: a WiFiClient written from one
// core while read on the other closed itself under load). Every message is small and
// disposable, so a full queue drops rather than blocks - which is why the touch messages are
// written to survive a lost one (see MSG_TOUCHES in protocol.h).
struct UpMsg { uint8_t len; uint8_t data[3 + TOUCH_MAX * 5]; };
static QueueHandle_t upQ;

static void txRaw(const uint8_t* p, size_t n) {
  if (!upQ || n > sizeof(UpMsg::data)) return;
  UpMsg m;
  m.len = (uint8_t)n;
  memcpy(m.data, p, n);
  xQueueSend(upQ, &m, 0);
}

enum : uint8_t {
  DROP_NONE = 0, DROP_READ_TIMEOUT, DROP_PEER_CLOSED, DROP_BAD_STRIP,
  DROP_BAD_TYPE, DROP_BAD_TEXT, DROP_WRITE_FAILED, DROP_BAD_TABLES,
};
static volatile uint8_t g_dropReason = DROP_NONE;

static bool flushUplink() {
  UpMsg m;
  while (xQueueReceive(upQ, &m, 0) == pdTRUE) {
    if (client.write(m.data, m.len) != m.len) {
      g_dropReason = DROP_WRITE_FAILED;
      return false;
    }
  }
  return true;
}

static void linkSendOpt(uint8_t key, int16_t value) {
  uint8_t m[4] = { MSG_OPT, key, (uint8_t)(value & 0xFF), (uint8_t)((value >> 8) & 0xFF) };
  txRaw(m, sizeof(m));
}

static void linkRequestFullRefresh() { linkSendOpt(OPT_REFRESH, 1); }

static void sendHello() {
  uint8_t m[11];
  size_t i = 0;
  m[i++] = MSG_HELLO;
  m[i++] = PROTO_VERSION;
  m[i++] = WS_W & 0xFF;  m[i++] = WS_W >> 8;
  m[i++] = WS_H & 0xFF;  m[i++] = WS_H >> 8;
  uint32_t heap = ESP.getFreeHeap();
  m[i++] = heap & 0xFF;         m[i++] = (heap >> 8) & 0xFF;
  m[i++] = (heap >> 16) & 0xFF; m[i++] = (heap >> 24) & 0xFF;
  m[i++] = (uint8_t)esp_reset_reason();
  client.write(m, i);
  linkSendOpt(OPT_CONTRAST,   g_set.contrast);
  linkSendOpt(OPT_GAMMA,      g_set.gamma);
  linkSendOpt(OPT_SHARPEN,    g_set.sharpen);
  linkSendOpt(OPT_SCALE_MODE, g_set.scaleMode);
  linkSendOpt(OPT_SRC_RES,    g_set.srcRes);
  linkSendOpt(OPT_DITHER,     g_set.dither);
  linkSendOpt(OPT_TOUCH_MODE, g_set.mouse);
  g_wfWait = false;        // a new session: marks only once this server is known to send them (OPT_SCREEN below)
  g_screenMarks = false;
  linkSendOpt(OPT_SCREEN, g_screen);
  linkSendOpt(OPT_STATS, g_set.stats);
  // The server sends FILM datagrams only to a panel that keeps their own tables.
  if (g_filmReady) linkSendOpt(OPT_FILM, 1);
  // Coded waterfalls (3.12): a new floor or contrast is a colour table, not the picture again.
  linkSendOpt(OPT_WFCODES, 7);   // 2: also MSG_WFVIEW / MSG_WFRESET; 3: also stores (tag in x, store-only rows); 4: MSG_SPECLINE; 5: dashed marks; 6: MSG_OVERLAY; 7: also on the APRS screen (6)
  if (g_scanMode && g_scanAuto) g_scanToggle = true;
  else if (g_scanMode) linkSendOpt(OPT_SCANNER, 1);
  // A new session starts with pictures on: a screen that is out says so again (see screenOffSet).
  if (g_screenOff) linkSendOpt(OPT_PAUSE, 1);
}

static void sendDiag(uint8_t wifiReason, uint32_t downtimeMs) {
  uint8_t m[6];
  size_t i = 0;
  m[i++] = MSG_DIAG;
  m[i++] = wifiReason;
  m[i++] = downtimeMs & 0xFF;         m[i++] = (downtimeMs >> 8) & 0xFF;
  m[i++] = (downtimeMs >> 16) & 0xFF; m[i++] = (downtimeMs >> 24) & 0xFF;
  txRaw(m, i);
}

static void sendAck(uint32_t seq, uint16_t blitMs, uint16_t fps10) {
  uint8_t m[9];
  size_t i = 0;
  m[i++] = MSG_ACK;
  m[i++] = seq & 0xFF;          m[i++] = (seq >> 8) & 0xFF;
  m[i++] = (seq >> 16) & 0xFF;  m[i++] = (seq >> 24) & 0xFF;
  m[i++] = blitMs & 0xFF;       m[i++] = blitMs >> 8;
  m[i++] = fps10 & 0xFF;        m[i++] = fps10 >> 8;
  txRaw(m, i);
}

static void sendScanCmd(uint8_t cmd) {
  const uint8_t m[2] = { MSG_SCANCMD, cmd };
  txRaw(m, sizeof(m));
}

static bool touchLinkUp() { return g_stats.connected && g_serverTouch; }

static void sendView(uint8_t phase, uint16_t cx, uint16_t cy, uint16_t dist) {
  if (!touchLinkUp()) return;
  const uint8_t m[8] = { MSG_VIEW, phase, (uint8_t)cx, (uint8_t)(cx >> 8),
                         (uint8_t)cy, (uint8_t)(cy >> 8), (uint8_t)dist, (uint8_t)(dist >> 8) };
  txRaw(m, sizeof(m));
  g_touchesSent = g_touchesSent + 1;
}

// ---------------------------------------------------------------- decoding

// Expands one strip payload into contiguous pixels. Colours are copied as opaque 16-bit
// tokens: they are already in the frame buffer's order.
static void decodeStrip(uint8_t mode, const uint8_t* src, uint32_t len, uint8_t* dst, uint32_t px) {
  uint16_t* out = (uint16_t*)dst;
  switch (mode) {
    case ENC_SOLID: {
      if (len < 2) break;
      uint16_t c;
      memcpy(&c, src, 2);
      for (uint32_t i = 0; i < px; i++) out[i] = c;
      break;
    }
    case ENC_RLE: {
      uint32_t i = 0, p = 0;
      while (i + 3 <= len && p < px) {
        uint32_t n = src[i];
        uint16_t c;
        memcpy(&c, src + i + 1, 2);
        i += 3;
        if (n > px - p) n = px - p;
        while (n--) out[p++] = c;
      }
      while (p < px) out[p++] = 0;
      break;
    }
    case ENC_PAL1: {
      if (len < 4) break;
      uint16_t pal[2];
      memcpy(pal, src, 4);
      const uint8_t* bits = src + 4;
      for (uint32_t p = 0; p < px; p++)
        out[p] = pal[(bits[p >> 3] >> (7 - (p & 7))) & 1];
      break;
    }
    case ENC_PAL4: {
      if (len < 1) break;
      uint8_t n = src[0];
      if (n == 0 || n > 16 || len < 1u + (uint32_t)n * 2u) break;
      uint16_t pal[16];
      memcpy(pal, src + 1, (size_t)n * 2);
      const uint8_t* nib = src + 1 + n * 2;
      for (uint32_t p = 0; p < px; p++) {
        uint8_t b = nib[p >> 1];
        out[p] = pal[(p & 1) ? (b & 0x0F) : (b >> 4)];
      }
      break;
    }
    default:
      break;
  }
}

// Where drawTask's time goes, cumulative since boot (/api/state "perf"; the reader takes
// differences): JPEG decoding (time, count, pixels) and copying into the frame buffer.
static volatile uint32_t g_perfJpegUs = 0, g_perfJpegN = 0, g_perfJpegPx = 0, g_perfBlitUs = 0;
static volatile uint32_t g_perfOpenUs = 0;   // the part of g_perfJpegUs spent in openRAM (header parse)

// ---------------------------------------------------------------- frame buffers (page flip)
//
// With three LCD buffers (board.h, s_fbs): a film frame is decoded into a buffer not on show and
// filmPresentTask switches the panel to it once the whole frame is in - 27.11: decoded straight
// into the buffer on show, every fast scene showed bands of two frames ("pasy"). Everything else
// (tiles, the waterfall) goes into the buffer on show and, while a switch waits for the next
// refresh, into the one asked for too. Before a switch, the new buffer takes from the one on show
// every tile it is behind on: g_tver holds, per buffer and tile, the seq of what it shows there
// (g_tverOk false: not kept up at all, take everything). gfx draws into buffer 0: the bar is
// copied to the others (barMirror), the full-screen pages bring buffer 0 back on show (fbHome).
static uint32_t* g_tver[3] = { nullptr, nullptr, nullptr };
static volatile bool g_tverOk[3] = { true, false, false };
static uint8_t  g_twrit[TILES_X * TILES_Y];        // tiles the frame being assembled has drawn
static volatile int8_t  g_asmBuf = -1;             // the buffer a film frame goes into, until shown or dropped
static volatile uint8_t g_asmPending = 0;          // its bands not decoded yet
static volatile bool    g_fbHomeHold = false;      // fbHome at work: no switches
static volatile uint32_t g_flips = 0, g_flipDrops = 0, g_flipTiles = 0;

// Switching is for the mirror (screen 0) only: the scanner page and the splash are gfx's, in
// buffer 0, and the waterfall of screen 1 is not tracked per tile.
static inline bool flipOn() {
  return s_nfbs >= 3 && g_tver[0] && !g_scanMode && g_screen == 0 && !g_fbHomeHold;
}

static inline void fbBlitTo(uint16_t* fb, int x, int y, int w, int h, const uint16_t* src, int srcStride) {
  uint16_t* d = fb + (uint32_t)(y + g_mirrorPhys) * LCD_W + x;
  const size_t bytes = (size_t)w * 2;
  for (int r = 0; r < h; r++) {
    memcpy(d, src, bytes);
    d += LCD_W;
    src += srcStride;
  }
}

// Copies a block of pixels onto the screen: the buffer on show and, while a switch to another
// waits, that one. Callers hold g_fbLock (switches are asked for under it).
static inline void fbBlit(int x, int y, int w, int h, const uint16_t* src, int srcStride) {
  uint32_t t0 = micros();
  uint8_t s = s_fbShown, a = s_fbAsked;
  fbBlitTo(s_fbs[s], x, y, w, h, src, srcStride);
  if (a != s) fbBlitTo(s_fbs[a], x, y, w, h, src, srcStride);
  g_perfBlitUs = g_perfBlitUs + (micros() - t0);
}

// Tile t now shows seq in the buffer(s) fbBlit draws into. Under g_fbLock.
static inline void tverMark(uint16_t t, uint32_t seq) {
  if (!g_tver[0]) return;
  g_tver[s_fbShown][t] = seq;
  g_tver[s_fbAsked][t] = seq;
}

// Pixels drawn without a seq (TCP strips, the waterfall, gfx): the buffers that did not get them
// are not kept up any more. Under g_fbLock.
static inline void fbUntracked() {
  if (!g_tver[0]) return;
  uint8_t s = s_fbShown, a = s_fbAsked;
  for (uint8_t i = 0; i < s_nfbs; i++)
    if (i != s && i != a) g_tverOk[i] = false;
}

// The bar's columns [x, x + w) from buffer 0 (gfx) into the other buffers. drawTask only.
static void barMirror(int x, int w) {
  if (s_nfbs < 3 || w <= 0) return;
  if (g_rot180) x = LCD_W - x - w;   // the bar is drawn turned, on the bottom rows
  for (int r = g_barPhys; r < g_barPhys + MIRROR_Y; r++) {
    const uint16_t* s = s_fbs[0] + (uint32_t)r * LCD_W + x;
    memcpy(s_fbs[1] + (uint32_t)r * LCD_W + x, s, (size_t)w * 2);
    memcpy(s_fbs[2] + (uint32_t)r * LCD_W + x, s, (size_t)w * 2);
  }
}

// Brings buffer k up to the one on show (s) wherever the frame decoded into k did not draw
// something at least as new: runs of tiles, a tile row at a time. Under g_fbLock.
static void fbCatchUp(uint8_t s, uint8_t k) {
  const uint32_t* vs = g_tver[s];
  uint32_t* vk = g_tver[k];
  const bool all = !g_tverOk[k];
  uint32_t n = 0;
  for (int ty = 0; ty < TILES_Y; ty++) {
    const int row = ty * TILES_X;
    int tx = 0;
    while (tx < TILES_X) {
      int t = row + tx;
      bool behind = (g_twrit[t] && (int32_t)(vk[t] - vs[t]) >= 0) ? false : (all || vk[t] != vs[t]);
      if (!behind) { tx++; continue; }
      int e = tx;
      for (;;) {
        vk[row + e] = vs[row + e];
        e++;
        if (e >= TILES_X) break;
        int u = row + e;
        bool b2 = (g_twrit[u] && (int32_t)(vk[u] - vs[u]) >= 0) ? false : (all || vk[u] != vs[u]);
        if (!b2) break;
      }
      const uint32_t off = (uint32_t)(ty * TILE_H + g_mirrorPhys) * LCD_W + tx * TILE_W;
      const size_t bytes = (size_t)(e - tx) * TILE_W * 2;
      for (int r = 0; r < TILE_H; r++)
        memcpy(s_fbs[k] + off + (uint32_t)r * LCD_W, s_fbs[s] + off + (uint32_t)r * LCD_W, bytes);
      n += e - tx;
      tx = e;
    }
  }
  g_tverOk[k] = true;
  g_flipTiles = g_flipTiles + n;
}

// Puts buffer 0 back on show, up to date: gfx draws there (the splash, the scanner page).
// drawTask only.
static void fbHome() {
  if (!g_tver[0]) return;
  g_fbHomeHold = true;
  uint32_t t0 = millis();
  while ((g_asmBuf >= 0 || s_fbShown != s_fbAsked) && millis() - t0 < 300) vTaskDelay(2);
  xSemaphoreTake(g_fbLock, portMAX_DELAY);
  uint8_t s = s_fbShown;
  if (s != 0) {
    memcpy(s_fbs[0] + (uint32_t)g_mirrorPhys * LCD_W, s_fbs[s] + (uint32_t)g_mirrorPhys * LCD_W, (size_t)WS_H * LCD_W * 2);
    memcpy(g_tver[0], g_tver[s], sizeof(uint32_t) * TILES_X * TILES_Y);
    g_tverOk[0] = true;
    lcdShow(0);
  }
  xSemaphoreGive(g_fbLock);
  t0 = millis();
  while (s_fbShown != 0 && millis() - t0 < 100) vTaskDelay(2);
  g_fbHomeHold = false;
}

// ---------------------------------------------------------------- the scanner cards' bubbles (4.12)
//
// (user: "w panelu skanera daj dymki z prawej jak na mirrorze") On the scanner's cards the spectrum lines and the
// waterfalls are drawn here and keep the server's tiles out, so a bubble at the top right - where the mirror has
// it - comes as an overlay (MSG_OVERLAY): its picture, kept on top while the waterfall moves on underneath. What
// it hides is kept in g_ovUnder (the hidden rows move on there too), so the waterfall is whole again when it
// goes. Only the rectangles drawn here take it: elsewhere the server's tiles carry the same bubble.
// The net task only - every waterfall and spectrum line is drawn there; wfForget, from any task, only counts.
#define OV_MAX_W 400
#define OV_MAX_H 200
#define OV_KEY   0x2108   // in the overlay's picture: not the bubble (its rounded corners, the gap between two)
struct OvRect { int16_t x, y, w, h; };                  // canvas pixels as drawn (upside down: turned by the server)
static OvRect    g_ov = { 0, 0, 0, 0 };                 // w 0: none
static uint16_t* g_ovPix[2]   = { nullptr, nullptr };   // the picture, [g_ovCur] in force, the other for the next
static uint16_t* g_ovUnder[2] = { nullptr, nullptr };   // what the panel would show there, the same way
static uint8_t   g_ovCur = 0;
static uint8_t*  g_ovRle = nullptr;                     // the message's runs as they came
static uint32_t  g_ovRleCap = 0;
static uint32_t  g_ovSeen = 0;                          // g_ovForget when last looked at

// The rectangles were forgotten (a new screen, layout or session): the overlay with them - the tiles paint there.
static inline void ovCheck() {
  const uint32_t f = g_ovForget;
  if (f != g_ovSeen) { g_ovSeen = f; g_ov.w = 0; }
}

// A row of the panel's own pixels into buffer fb at canvas (px, py), w long: where the overlay is, the row goes
// under it (kept) and shows only beside the bubble. Under g_fbLock.
static void ovRow(uint16_t* fb, int px, int py, int w, const uint16_t* src) {
  uint16_t* d = fb + (uint32_t)(py + g_mirrorPhys) * LCD_W + px;
  const OvRect& o = g_ov;
  const int a = px > o.x ? px : o.x, b = px + w < o.x + o.w ? px + w : o.x + o.w;
  if (!o.w || py < o.y || py >= o.y + o.h || a >= b) { memcpy(d, src, (size_t)w * 2); return; }
  if (a > px) memcpy(d, src, (size_t)(a - px) * 2);
  if (b < px + w) memcpy(d + (b - px), src + (b - px), (size_t)(px + w - b) * 2);
  const int32_t base = (int32_t)(py - o.y) * o.w - o.x;   // + canvas x = the overlay's pixel
  uint16_t* u = g_ovUnder[g_ovCur];
  const uint16_t* p = g_ovPix[g_ovCur];
  for (int x = a; x < b; x++) {
    const uint16_t v = src[x - px], q = p[base + x];
    u[base + x] = v;
    d[x - px] = q == OV_KEY ? v : q;
  }
}

// One pixel of a spectrum line at canvas (cx, cy) into buffer k, the same way (upside down: the other corner).
static inline void specPut(int k, int cx, int cy, uint16_t v) {
  if (g_rot180) { cx = WS_W - 1 - cx; cy = WS_H - 1 - cy; }
  const OvRect& o = g_ov;
  if (o.w && cx >= o.x && cx < o.x + o.w && cy >= o.y && cy < o.y + o.h) {
    const int32_t i = (int32_t)(cy - o.y) * o.w + (cx - o.x);
    g_ovUnder[g_ovCur][i] = v;
    const uint16_t q = g_ovPix[g_ovCur][i];
    if (q != OV_KEY) v = q;
  }
  s_fbs[k][(uint32_t)(cy + g_mirrorPhys) * LCD_W + cx] = v;
}

#define WF_SCROLL_CHUNK  8     // rows moved between two pauses (wfScrollIn)
#define WF_SCROLL_GAP_US 100   // the pause, PSRAM left to the LCD

// wfScrollIn where the overlay covers part of the rectangle - rows [ia, ib), columns [ja, jb) of it: what the bubble
// hides moves on in g_ovUnder and its far row comes out past the bubble; the bubble stays. Under g_fbLock.
static void ovScrollIn(uint16_t x, uint16_t y, uint16_t w, uint16_t h, bool fresh, const uint16_t* row,
                       const uint8_t* bs, bool up, int ia, int ib, int ja, int jb) {
  static uint16_t edge[OV_MAX_W];
  const OvRect& o = g_ov;
  uint16_t* U = g_ovUnder[g_ovCur];
  const uint16_t* P = g_ovPix[g_ovCur];
  const int n = jb - ja;
  const size_t nb = (size_t)n * 2;
  // The overlay's pixel of the rectangle's row r, column ja.
  auto at = [&](int r) -> int32_t { return (int32_t)(y + r - o.y) * o.w + (x + ja - o.x); };
  const uint16_t* fb0 = s_fbs[bs[0]] + (uint32_t)(y + g_mirrorPhys) * LCD_W + x;   // as it is, before the move
  if (fresh) for (int r = ia; r < ib; r++) memset(U + at(r), 0, nb);
  // The hidden part one row on; the row it gets from outside: the new one, or the screen's next to the bubble.
  if (!up) {
    memcpy(edge, U + at(ib - 1), nb);
    for (int r = ib - 1; r > ia; r--) memcpy(U + at(r), U + at(r - 1), nb);
    if (ia == 0) memcpy(U + at(0), row + ja, nb);
    else if (fresh) memset(U + at(ia), 0, nb);
    else memcpy(U + at(ia), fb0 + (uint32_t)(ia - 1) * LCD_W + ja, nb);
  } else {
    memcpy(edge, U + at(ia), nb);
    for (int r = ia; r < ib - 1; r++) memcpy(U + at(r), U + at(r + 1), nb);
    if (ib == h) memcpy(U + at(h - 1), row + ja, nb);
    else if (fresh) memset(U + at(ib - 1), 0, nb);
    else memcpy(U + at(ib - 1), fb0 + (uint32_t)ib * LCD_W + ja, nb);
  }
  for (int k = 0; k < (bs[1] != bs[0] ? 2 : 1); k++) {
    uint16_t* top = s_fbs[bs[k]] + (uint32_t)(y + g_mirrorPhys) * LCD_W + x;
    if (fresh)
      for (int r = 0; r < h; r++) memset(top + (uint32_t)r * LCD_W, 0, (size_t)w * 2);
    // A row in the bubble's rows: beside it from s, in its columns the bubble or what it hides.
    auto inside = [&](uint16_t* d, const uint16_t* s, int r) {
      if (ja) memcpy(d, s, (size_t)ja * 2);
      if (jb < w) memcpy(d + jb, s + jb, (size_t)(w - jb) * 2);
      const uint16_t* u = U + at(r);
      const uint16_t* p = P + at(r);
      for (int c = 0; c < n; c++) d[ja + c] = p[c] == OV_KEY ? u[c] : p[c];
    };
    // The row the hidden part's far row moves into.
    auto past = [&](uint16_t* d, const uint16_t* s) {
      if (ja) memcpy(d, s, (size_t)ja * 2);
      memcpy(d + ja, edge, nb);
      if (jb < w) memcpy(d + jb, s + jb, (size_t)(w - jb) * 2);
    };
    if (!up) {
      for (int r = h - 1; r > 0; r--) {
        uint16_t* d = top + (uint32_t)r * LCD_W;
        const uint16_t* s = d - LCD_W;
        if (r >= ia && r < ib) inside(d, s, r);
        else if (r == ib) past(d, s);
        else memcpy(d, s, (size_t)w * 2);
        if ((r % WF_SCROLL_CHUNK) == 0) delayMicroseconds(WF_SCROLL_GAP_US);
      }
      if (ia == 0) inside(top, row, 0);
      else memcpy(top, row, (size_t)w * 2);
    } else {
      for (int r = 0; r < h - 1; r++) {
        uint16_t* d = top + (uint32_t)r * LCD_W;
        const uint16_t* s = d + LCD_W;
        if (r >= ia && r < ib) inside(d, s, r);
        else if (r == ia - 1) past(d, s);
        else memcpy(d, s, (size_t)w * 2);
        if ((r % WF_SCROLL_CHUNK) == WF_SCROLL_CHUNK - 1) delayMicroseconds(WF_SCROLL_GAP_US);
      }
      uint16_t* d = top + (uint32_t)(h - 1) * LCD_W;
      if (ib == h) inside(d, row, h - 1);
      else memcpy(d, row, (size_t)w * 2);
    }
  }
}

// ---------------------------------------------------------------- coded waterfalls (3.12)
//
// The scanner's waterfalls kept here as one byte per pixel (a code: the signal in dB, from the server)
// and drawn through a colour table the server sends (MSG_WFLUT). A new floor or contrast is then 512
// bytes and a redraw from memory in a few tens of ms - before, the lupa's whole picture came again
// over the link, ~560 KB drawn row by row ("rysuje się jak jpg z 1990 roku od góry do dołu").
// (WfCodes: wfcodes.h; g_wc next to WfRect.)

// The slot of the waterfall at (x, y), taken (and its table set to grey) if new; with w and h, its
// buffer made to hold w x h codes (kept when it already does).
static WfCodes* wcSlot(uint16_t x, uint16_t y, uint16_t w, uint16_t h) {
  WfCodes* c = nullptr;
  // A store (a tag in x's top bits) is that radio's lupa wherever the view puts it (another view moves
  // it, it starts again in its own slot); the cards by their place.
  const uint16_t tag = x & (uint16_t)~WF_X_MASK;
  for (auto& s : g_wc)
    if (s.used && (tag ? (s.x & (uint16_t)~WF_X_MASK) == tag : (s.x == x && s.y == y))) { c = &s; break; }
  if (!c) for (auto& s : g_wc) if (!s.used) { c = &s; break; }
  if (!c) { c = &g_wc[g_wcNext]; g_wcNext = (g_wcNext + 1) % WC_SLOTS; }
  if (!c->used || c->x != x || c->y != y) {
    c->used = true; c->x = x; c->y = y; c->w = 0; c->h = 0; c->top = 0; c->tview = false;
    for (int i = 0; i < 256; i++) {   // grey until the server's colours come
      uint16_t v = ((i >> 3) << 11) | ((i >> 2) << 5) | (i >> 3);
      c->lut[i] = (uint16_t)((v >> 8) | (v << 8));
    }
  }
  if (w && h && (c->w != w || c->h != h || !c->buf)) {
    uint32_t need = (uint32_t)w * h;
    if (!c->buf || c->cap < need) {
      if (c->buf) heap_caps_free(c->buf);
      c->buf = (uint8_t*)heap_caps_malloc(need, MALLOC_CAP_SPIRAM | MALLOC_CAP_8BIT);
      c->cap = c->buf ? need : 0;
    }
    if (!c->buf) { c->w = c->h = 0; return nullptr; }
    memset(c->buf, 0, need);
    c->w = w; c->h = h; c->top = 0; c->tview = false;
  }
  return c;
}

// Codes to frame-buffer pixels (stretched while two fingers zoom), backwards when upside down.
static void wcRow(const WfCodes& c, const uint8_t* src, uint16_t* dst, bool up) {
  if (c.tview && c.tidx) {
    for (uint16_t i = 0; i < c.w; i++) {
      uint16_t s = c.tidx[i];
      dst[up ? c.w - 1 - i : i] = s == 0xFFFF ? c.lut[0] : c.lut[src[s]];
    }
  } else if (!up) for (uint16_t i = 0; i < c.w; i++) dst[i] = c.lut[src[i]];
  else            for (uint16_t i = 0; i < c.w; i++) dst[c.w - 1 - i] = c.lut[src[i]];
}

// The whole rectangle from the codes, into the buffer on show and the one asked for. Under no lock.
static void wcRedraw(const WfCodes& c) {
  if (!c.buf || !c.w || !c.h) return;
  const bool up = g_rot180;
  const uint16_t cx = c.x & WF_X_MASK;   // the store tag off: where it is drawn
  const uint16_t rx = up ? WS_W - cx - c.w : cx, ry = up ? WS_H - c.y - c.h : c.y;
  uint16_t* rgb = g_wcRgb;
  // The buffers' lock 16 rows at a time: a whole stretched redraw takes tens of ms, and the draw task
  // (the strip, the bar) must not wait that long for it.
  for (uint16_t r0 = 0; r0 < c.h; r0 += 16) {
    xSemaphoreTake(g_fbLock, portMAX_DELAY);
    if (wfGone()) { xSemaphoreGive(g_fbLock); return; }   // the screen changed meanwhile (5.12)
    uint8_t bs[2] = { s_fbShown, s_fbAsked };
    for (uint16_t r = r0; r < c.h && r < r0 + 16; r++) {
      wcRow(c, c.buf + (uint32_t)((c.top + r) % c.h) * c.w, rgb, up);
      const uint16_t dy = up ? c.h - 1 - r : r;
      for (int k = 0; k < (bs[1] != bs[0] ? 2 : 1); k++)
        ovRow(s_fbs[bs[k]], rx, ry + dy, c.w, rgb);   // under the scanner's bubble, if one is there (4.12)
    }
    fbUntracked();
    xSemaphoreGive(g_fbLock);
  }
}

// The APRS screen's audio waterfalls (13.12, user: "nie podoba mi się nadal płynność a w zasadzie jej brak", "duży
// wodospad ale i mały ma działać płynnie", "weź to dobrze zrób"). Measured with the first panel-drawn version:
//  - moved in place, 0.5 MB a row for the big one, a move took about one refresh (25.6 ms): nearly every refresh
//    showed the waterfall half moved;
//  - drawn and switched to row by row, the rows still came over WiFi 30-134 ms apart for 62.5 ms (one in ~35 late),
//    and 16 rows a second against 39 refreshes left each row on show for 2 or 3 of them.
// Now the rows wait in a small queue (g_wfq) and a task of their own (wfPresentTask) shows one every second refresh -
// the server makes them at exactly that pace (51.25 ms) - from a buffer drawn ahead: the next waterfall goes whole
// into the buffer neither on show nor asked for, and at the refresh it is due the panel is switched to it (the film's
// page flip). Every refresh shows one whole waterfall, each row for two refreshes. Only on the APRS screen (the
// scanner's waterfalls stay as they were) and only with three buffers.
static volatile uint32_t g_wfRows = 0, g_wfGapMax = 0, g_wfGapsLate = 0, g_wfFlipRows = 0, g_wfDrawMax = 0, g_wfDrawSum = 0;
static uint32_t g_wfLastMs = 0;

#define WFQ_N 16   // rows waiting (a power of two)
struct WfqRow { uint16_t x, y, w, h; uint32_t epoch; bool clear; };
static WfqRow   g_wfq[WFQ_N];
static uint8_t* g_wfqCodes = nullptr;                    // WFQ_N rows of WS_W codes (PSRAM)
static volatile uint32_t g_wfqHead = 0, g_wfqTail = 0;   // rows taken / rows come
static SemaphoreHandle_t g_wcMux = nullptr;              // g_wc (codes, colours, slots): the net task and the presenter
static WfCodes* volatile g_wfqRedraw = nullptr;          // a waterfall to show again (its colours or picture changed)
static uint16_t* g_wfqRgb = nullptr;                     // the presenter's scratch row (PSRAM)
static volatile bool g_wfqOn = false;                    // the presenter is there

// The APRS screen's waterfalls go through the presenter (three buffers, not upside-down portrait).
static inline bool wfqScreen() {
  return g_wfqOn && g_screen == 6 && !g_scanMode && !g_rot90 && s_nfbs >= 3 && g_tver[0] && !g_fbHomeHold;
}

// Waterfall c whole into buffer k (not on show, not asked for), the newest row on top, with the bubble over it; the
// buffers' lock 16 rows at a time (the bubble may change meanwhile), a pause every WF_SCROLL_CHUNK rows: PSRAM left
// to the LCD's refills.
static void wcDrawInto(const WfCodes& c, uint8_t k, uint16_t* rgb) {
  const bool up = g_rot180;
  const uint16_t cx = c.x & WF_X_MASK;
  const uint16_t rx = up ? WS_W - cx - c.w : cx, ry = up ? WS_H - c.y - c.h : c.y;
  for (uint16_t r0 = 0; r0 < c.h; r0 += 16) {
    xSemaphoreTake(g_fbLock, portMAX_DELAY);
    for (uint16_t r = r0; r < c.h && r < r0 + 16; r++) {
      wcRow(c, c.buf + (uint32_t)((c.top + r) % c.h) * c.w, rgb, up);
      ovRow(s_fbs[k], rx, ry + (up ? c.h - 1 - r : r), c.w, rgb);
    }
    xSemaphoreGive(g_fbLock);
    delayMicroseconds(WF_SCROLL_GAP_US);
  }
}

static uint8_t* g_wfqRow = nullptr;   // the presenter's row being taken (PSRAM)

static void wfPresentTask(void*) {
  uint8_t* row = g_wfqRow;
  int8_t prepared = -1;          // the buffer drawn for the next switch
  uint32_t prepEpoch = 0;
  WfCodes* prepSlot = nullptr;
  uint32_t lastShow = 0;         // s_lcd.frames at the last switch
  bool running = false;
  uint32_t waitFrom = 0;
  for (;;) {
    xSemaphoreTake(g_vsyncSem, pdMS_TO_TICKS(40));   // a refresh begins
    if (!wfqScreen()) {
      g_wfqHead = g_wfqTail;
      g_wfqRedraw = nullptr;
      prepared = -1;
      running = false;
      continue;
    }
    const uint32_t frame = s_lcd.frames;
    uint32_t queued = g_wfqTail - g_wfqHead;
    // 1. The one drawn ahead, at its refresh: every second one (behind - more than 4 waiting - every one).
    if (prepared >= 0) {
      if (prepEpoch != g_ovForget) prepared = -1;   // another screen or layout meanwhile
      else if (((int32_t)(frame - lastShow) >= 2 || queued > 4) && s_fbShown == s_fbAsked && prepared != s_fbShown) {
        xSemaphoreTake(g_fbLock, portMAX_DELAY);
        bool shown = false;
        if (prepEpoch == g_ovForget && s_fbShown == s_fbAsked) {
          // The tiles that came since it was drawn. One that must take everything (something drawn untracked meanwhile)
          // brings the old waterfall along: drawn again next time instead.
          const bool all = !g_tverOk[prepared];
          fbCatchUp(s_fbShown, prepared);
          if (!all) {
            lcdShow(prepared);
            g_flips = g_flips + 1;
            g_wfFlipRows = g_wfFlipRows + 1;
            lastShow = frame;
            shown = true;
          }
        }
        xSemaphoreGive(g_fbLock);
        if (!shown && prepSlot) g_wfqRedraw = prepSlot;
        prepared = -1;
      }
      if (prepared >= 0) continue;   // not yet its refresh
    }
    // 2. The next one, drawn ahead into the buffer neither on show nor asked for.
    queued = g_wfqTail - g_wfqHead;
    WfCodes* redraw = g_wfqRedraw;
    if (!queued && !redraw) { running = false; continue; }
    if (!running && queued < 2 && !redraw) {
      // Starting: two rows in hand first (a late one is covered then), at most 120 ms.
      if (!waitFrom) waitFrom = millis();
      if (millis() - waitFrom < 120) continue;
    }
    running = true;
    waitFrom = 0;
    const uint8_t sh = s_fbShown, as = s_fbAsked;
    const uint8_t k = sh == as ? (uint8_t)((sh + 1) % 3) : (uint8_t)(3 - sh - as);
    xSemaphoreTake(g_wcMux, portMAX_DELAY);
    WfCodes* c = nullptr;
    uint32_t ep = g_ovForget;
    if (queued) {
      for (int i = 0; i < (queued > 6 ? 2 : 1); i++) {   // far behind: two rows a switch
        const uint32_t h0 = g_wfqHead;
        __sync_synchronize();
        const WfqRow q = g_wfq[h0 % WFQ_N];
        memcpy(row, g_wfqCodes + (h0 % WFQ_N) * WS_W, q.w);
        g_wfqHead = h0 + 1;
        if (q.epoch != g_ovForget) continue;   // from before another screen or layout
        WfCodes* s = wcSlot(q.x, q.y, q.w, q.h);
        if (!s || !s->buf) continue;
        if (q.clear) memset(s->buf, 0, (size_t)q.w * q.h);
        s->top = (uint16_t)((s->top + s->h - 1) % s->h);
        memcpy(s->buf + (uint32_t)s->top * s->w, row, s->w);
        c = s;
        ep = q.epoch;
      }
      if (redraw && redraw != c) { /* another waterfall's redraw: next time */ } else g_wfqRedraw = nullptr;
    } else {
      c = redraw;
      g_wfqRedraw = nullptr;
    }
    if (c && c->buf && c->w && c->h && ep == g_ovForget) {
      xSemaphoreTake(g_fbLock, portMAX_DELAY);
      fbCatchUp(s_fbAsked, k);   // the newest picture (the one asked for) everywhere but the waterfall
      xSemaphoreGive(g_fbLock);
      const uint32_t t0 = micros();
      wcDrawInto(*c, k, g_wfqRgb);
      const uint32_t dt = micros() - t0;
      if (dt > g_wfDrawMax) g_wfDrawMax = dt;
      g_wfDrawSum = g_wfDrawSum + dt;
      prepared = (int8_t)k;
      prepEpoch = ep;
      prepSlot = c;
    }
    xSemaphoreGive(g_wcMux);
  }
}

// A new top row of the waterfall (x, y, w, h) in frame-buffer pixels: the rectangle one row down (up,
// upside down), the row in; cleared first when asked or when it was not being drawn (MSG_WFLINE's rules).
static void wfScrollIn(uint16_t x, uint16_t y, uint16_t w, uint16_t h, bool clearFirst, uint16_t* row) {
  // The panel upside down: the rectangle at the other corner, the row backwards, and the
  // waterfall running up (its newest row is the user's top = the screen's bottom).
  const bool up = g_rot180;
  if (up) {
    x = WS_W - x - w;
    y = WS_H - y - h;
    for (int i = 0, j = w - 1; i < j; i++, j--) { uint16_t t = row[i]; row[i] = row[j]; row[j] = t; }
  }
  // The scanner's bubble over part of the rectangle (4.12): rows [ia, ib), columns [ja, jb) of it.
  const OvRect o = g_ov;
  const int ia = o.y > (int)y ? o.y - y : 0, ib = o.y + o.h < (int)(y + h) ? o.y + o.h - y : h;
  const int ja = o.x > (int)x ? o.x - x : 0, jb = o.x + o.w < (int)(x + w) ? o.x + o.w - x : w;
  xSemaphoreTake(g_fbLock, portMAX_DELAY);
  if (wfGone()) { xSemaphoreGive(g_fbLock); return; }   // the screen changed meanwhile (5.12): not drawn
  uint8_t bs[2] = { s_fbShown, s_fbAsked };
  // The first row after a pause: from now on the tiles stay out of the rectangle, so whatever
  // the screen had there before (27.11: the desktop) is cleared first.
  bool fresh = clearFirst || !wfLive(x, y);
  if (o.w && ia < ib && ja < jb) {
    ovScrollIn(x, y, w, h, fresh, row, bs, up, ia, ib, ja, jb);
    fbUntracked();
    xSemaphoreGive(g_fbLock);
    wfNote(x, y, w, h);
    return;
  }
  for (int k = 0; k < (bs[1] != bs[0] ? 2 : 1); k++) {
    uint16_t* top = s_fbs[bs[k]] + (uint32_t)(y + g_mirrorPhys) * LCD_W + x;
    if (fresh)
      for (int r = 0; r < h; r++) memset(top + (uint32_t)r * LCD_W, 0, (size_t)w * 2);
    // The move pauses for a moment every WF_SCROLL_CHUNK rows, leaving PSRAM to the LCD's bounce-buffer refills
    // (3.12, measured: the lupa's 720x272..400 waterfall moved 0.4-0.6 MB in one burst per row and ~280 refills a
    // minute came late - lcdJumps - against ~15 with the cards). The lock stays: the buffers must not change under it.
    if (!up) {
      for (int r = h - 1; r > 0; r--) {
        memcpy(top + (uint32_t)r * LCD_W, top + (uint32_t)(r - 1) * LCD_W, (size_t)w * 2);
        if ((r % WF_SCROLL_CHUNK) == 0) delayMicroseconds(WF_SCROLL_GAP_US);
      }
      memcpy(top, row, (size_t)w * 2);
    } else {
      for (int r = 0; r < h - 1; r++) {
        memcpy(top + (uint32_t)r * LCD_W, top + (uint32_t)(r + 1) * LCD_W, (size_t)w * 2);
        if ((r % WF_SCROLL_CHUNK) == WF_SCROLL_CHUNK - 1) delayMicroseconds(WF_SCROLL_GAP_US);
      }
      memcpy(top + (uint32_t)(h - 1) * LCD_W, row, (size_t)w * 2);
    }
  }
  fbUntracked();
  xSemaphoreGive(g_fbLock);
  wfNote(x, y, w, h);
}

// ---------------------------------------------------------------- spectrum lines (3.12)
//
// The scanner's spectrum lines drawn here from about a kilobyte (MSG_SPECLINE): sent as tiles they took
// ~500 KB/s at 15 frames, came in pieces as datagrams arrived, and the server drew its whole screen again
// for every row (user: "widmo zacina"). The background (gradient, grid rows, upright marks: the filter's
// edges, the tuned frequency) is drawn once; then the line moves by erasing its old rows and drawing its
// new ones, column by column.
static SpecLine g_spec[3] = {};      // (the type: wfcodes.h) the cards' two and the lupa's
static uint16_t g_specRowBg[WS_H];   // the background per row of the line being drawn

static void specInvalidate() { for (auto& s : g_spec) s.valid = false; }

static inline uint16_t specPx(const uint8_t* rgb) {
  uint16_t v = ((rgb[0] >> 3) << 11) | ((rgb[1] >> 2) << 5) | (rgb[2] >> 3);
  return (uint16_t)((v >> 8) | (v << 8));   // as the frame buffer holds it
}

static SpecLine* specSlot(uint16_t x, uint16_t y, uint16_t w, uint16_t h) {
  SpecLine* s = nullptr;
  for (auto& t : g_spec) if (t.used && t.x == x && t.y == y) { s = &t; break; }
  if (!s) for (auto& t : g_spec) if (!t.used) { s = &t; break; }
  if (!s) s = &g_spec[0];
  if (!s->used || s->x != x || s->y != y || s->w != w || s->h != h) {
    s->used = true; s->x = x; s->y = y; s->w = w; s->h = h; s->valid = false;
  }
  if (!s->cap) {
    s->lo = (int16_t*)heap_caps_malloc(WS_W * 2, MALLOC_CAP_SPIRAM | MALLOC_CAP_8BIT);
    s->hi = (int16_t*)heap_caps_malloc(WS_W * 2, MALLOC_CAP_SPIRAM | MALLOC_CAP_8BIT);
    if (!s->lo || !s->hi) { s->used = false; return nullptr; }
    s->cap = WS_W;
    s->valid = false;
  }
  return s;
}

// (A pixel of the line goes to the frame buffer through specPut, above: under the scanner's bubble, if one is there.)

// The upright mark over column i at row r, if any (it is drawn over the line). A mark whose width has bit 7
// set is dashed (3.12, user: "linie BW przerywane", OPT_WFCODES 5): SPEC_DASH rows drawn, as many left out.
#define SPEC_DASH 4
static inline bool specMark(const SpecLine& s, uint16_t i, uint16_t r, const uint16_t* markPx, uint16_t& px) {
  for (uint8_t m = 0; m < s.nMarks; m++) {
    if (i < s.mx[m] || i >= s.mx[m] + (s.mw[m] & 0x7F)) continue;
    if ((s.mw[m] & 0x80) && ((r / SPEC_DASH) & 1)) continue;
    px = markPx[m];
    return true;
  }
  return false;
}

// The line's rows in column i: from the previous column's height to this one's (a connected line).
static inline void specSpan(const SpecLine& s, const uint16_t* ly, uint16_t i, int16_t& a, int16_t& b) {
  uint16_t v = ly[i], u = i ? ly[i - 1] : ly[i];
  if (v == 0xFFFF || v >= s.h) { a = 1; b = 0; return; }
  if (u == 0xFFFF || u >= s.h) u = v;
  a = (int16_t)(v < u ? v : u);
  b = (int16_t)(v < u ? u : v);
}

static void specDraw(SpecLine& s, const uint16_t* ly, bool full) {
  const uint16_t linePx = specPx(s.rgb[0]);
  uint16_t markPx[SPEC_MAX_MARKS];
  for (uint8_t m = 0; m < s.nMarks; m++) markPx[m] = specPx(s.mrgb[m]);
  // The background per row: the gradient from top to bottom, the grid rows in their colour.
  for (uint16_t r = 0; r < s.h; r++) {
    uint8_t c[3];
    for (int j = 0; j < 3; j++) c[j] = (uint8_t)(s.rgb[1][j] + ((int)s.rgb[2][j] - (int)s.rgb[1][j]) * r / (s.h > 1 ? s.h - 1 : 1));
    g_specRowBg[r] = specPx(c);
  }
  const uint16_t gridPx = specPx(s.rgb[3]);
  for (uint8_t g = 0; g < s.nGrid; g++) if (s.gy[g] < s.h) g_specRowBg[s.gy[g]] = gridPx;
  uint16_t px;
  if (full) {
    for (uint16_t i = 0; i < s.w; i++) specSpan(s, ly, i, s.lo[i], s.hi[i]);
    for (uint16_t r0 = 0; r0 < s.h; r0 += 16) {
      xSemaphoreTake(g_fbLock, portMAX_DELAY);
      if (wfGone()) { xSemaphoreGive(g_fbLock); return; }   // the screen changed meanwhile (5.12)
      uint8_t bs[2] = { s_fbShown, s_fbAsked };
      for (uint16_t r = r0; r < s.h && r < r0 + 16; r++)
        for (uint16_t i = 0; i < s.w; i++) {
          if (!specMark(s, i, r, markPx, px)) px = (r >= s.lo[i] && r <= s.hi[i]) ? linePx : g_specRowBg[r];
          for (int k = 0; k < (bs[1] != bs[0] ? 2 : 1); k++) specPut(bs[k], s.x + i, s.y + r, px);
        }
      fbUntracked();
      xSemaphoreGive(g_fbLock);
    }
    return;
  }
  // Only what moved: the old rows the line left back to their background, the new ones in its colour.
  xSemaphoreTake(g_fbLock, portMAX_DELAY);
  if (wfGone()) { xSemaphoreGive(g_fbLock); return; }   // the screen changed meanwhile (5.12; drawn whole next time)
  uint8_t bs[2] = { s_fbShown, s_fbAsked };
  for (uint16_t i = 0; i < s.w; i++) {
    int16_t a, b;
    specSpan(s, ly, i, a, b);
    const int16_t oa = s.lo[i], ob = s.hi[i];
    if (a == oa && b == ob) continue;
    uint16_t mark;
    for (int16_t r = oa; r <= ob; r++)
      if (r < a || r > b) {
        px = specMark(s, i, (uint16_t)r, markPx, mark) ? mark : g_specRowBg[r];
        for (int k = 0; k < (bs[1] != bs[0] ? 2 : 1); k++) specPut(bs[k], s.x + i, s.y + r, px);
      }
    for (int16_t r = a; r <= b; r++)
      if (r < oa || r > ob) {
        px = specMark(s, i, (uint16_t)r, markPx, mark) ? mark : linePx;
        for (int k = 0; k < (bs[1] != bs[0] ? 2 : 1); k++) specPut(bs[k], s.x + i, s.y + r, px);
      }
    s.lo[i] = a;
    s.hi[i] = b;
  }
  fbUntracked();
  xSemaphoreGive(g_fbLock);
}

// The columns of the marks that moved - where they were and where they are - whole and at once, under one lock
// (3.12, user: the gold line "załamuje się zgodnie z poziomymi kreskami": a moved mark used to redraw the whole
// spectrum 16 rows at a time, into the buffer on show too, and the LCD showed it half in the old place, half in the
// new). A few columns of the spectrum's height: well under a millisecond.
static void specMarkCols(SpecLine& s, const uint16_t* oldX, const uint8_t* oldW, uint8_t oldN) {
  const uint16_t linePx = specPx(s.rgb[0]);
  uint16_t markPx[SPEC_MAX_MARKS];
  for (uint8_t m = 0; m < s.nMarks; m++) markPx[m] = specPx(s.mrgb[m]);
  xSemaphoreTake(g_fbLock, portMAX_DELAY);
  if (wfGone()) { xSemaphoreGive(g_fbLock); return; }   // the screen changed meanwhile (5.12)
  uint8_t bs[2] = { s_fbShown, s_fbAsked };
  for (int pass = 0; pass < 2; pass++) {
    const uint8_t n = pass == 0 ? oldN : s.nMarks;
    for (uint8_t m = 0; m < n; m++) {
      const uint16_t x0 = pass == 0 ? oldX[m] : s.mx[m];
      const uint8_t w = (pass == 0 ? oldW[m] : s.mw[m]) & 0x7F;
      for (uint16_t i = x0; i < x0 + w && i < s.w; i++)
        for (uint16_t r = 0; r < s.h; r++) {
          uint16_t px;
          if (!specMark(s, i, r, markPx, px)) px = (r >= s.lo[i] && r <= s.hi[i]) ? linePx : g_specRowBg[r];
          for (int k = 0; k < (bs[1] != bs[0] ? 2 : 1); k++) specPut(bs[k], s.x + i, s.y + r, px);
        }
    }
  }
  fbUntracked();
  xSemaphoreGive(g_fbLock);
}

// ---------------------------------------------------------------- network task

static bool readExact(uint8_t* dst, size_t n) {
  size_t got = 0;
  uint32_t deadline = millis() + 4000;
  while (got < n) {
    if (!flushUplink()) return false;
    int r = client.read(dst + got, n - got);
    if (r > 0) {
      got += r;
      g_stats.bytesIn += r;
      deadline = millis() + 4000;
      continue;
    }
    if (!client.connected()) { g_dropReason = DROP_PEER_CLOSED; return false; }
    if ((int32_t)(millis() - deadline) > 0) { g_dropReason = DROP_READ_TIMEOUT; return false; }
    vTaskDelay(1);
  }
  return true;
}

static uint16_t rdU16(const uint8_t* p) { return (uint16_t)(p[0] | (p[1] << 8)); }

static uint32_t rdU32(const uint8_t* p) {
  return (uint32_t)p[0] | ((uint32_t)p[1] << 8) | ((uint32_t)p[2] << 16) | ((uint32_t)p[3] << 24);
}

static uint32_t lastRefreshRequest = 0;

// Writes the JPEG header the server left out (SOI, the given tables, SOF0 4:2:0, SOS) in front
// of a scan that sits at buf + JPEG_HDR_RESERVE, and EOI after it. Returns the offset of the
// complete JPEG within buf, or -1 without tables.
static int jpegAssembleWith(uint8_t* buf, uint16_t w, uint16_t h, uint32_t scanLen,
                            const uint8_t* tables, uint16_t tablesLen) {
  if (tablesLen == 0) return -1;
  uint16_t hdrLen = 2 + tablesLen + 19 + 14;
  uint8_t* hp = buf + JPEG_HDR_RESERVE - hdrLen;
  *hp++ = 0xFF; *hp++ = 0xD8;
  memcpy(hp, tables, tablesLen); hp += tablesLen;
  const uint8_t sof[19] = {
    0xFF, 0xC0, 0x00, 17, 8, (uint8_t)(h >> 8), (uint8_t)h, (uint8_t)(w >> 8), (uint8_t)w,
    3, 1, 0x22, 0, 2, 0x11, 1, 3, 0x11, 1 };
  memcpy(hp, sof, sizeof(sof)); hp += sizeof(sof);
  const uint8_t sos[14] = { 0xFF, 0xDA, 0x00, 12, 3, 1, 0x00, 2, 0x11, 3, 0x11, 0, 63, 0 };
  memcpy(hp, sos, sizeof(sos));
  buf[JPEG_HDR_RESERVE + scanLen]     = 0xFF;
  buf[JPEG_HDR_RESERVE + scanLen + 1] = 0xD9;
  return JPEG_HDR_RESERVE - hdrLen;
}

// The tiles' strips: the session's tables (MSG_JPEGTABLES).
static int jpegAssemble(uint8_t* buf, uint16_t w, uint16_t h, uint32_t scanLen) {
  return jpegAssembleWith(buf, w, h, scanLen, g_jpgTables, g_jpgTablesLen);
}

static bool handleFrame() {
  uint8_t hdr[10];
  if (!readExact(hdr, sizeof(hdr))) return false;
  uint32_t seq    = rdU32(hdr);
  uint16_t strips = rdU16(hdr + 4);
  bool skipped = false;

  for (uint16_t s = 0; s < strips; s++) {
    uint8_t sh[STRIP_HDR_BYTES];
    if (!readExact(sh, sizeof(sh))) return false;
    uint16_t x = rdU16(sh), y = rdU16(sh + 2), w = rdU16(sh + 4), h = rdU16(sh + 6);
    uint8_t  mode = sh[8];
    uint32_t len  = rdU32(sh + 9);

    uint32_t px = (uint32_t)w * h;
    if (px == 0 || px > MAX_STRIP_PX || len > MAX_STRIP_BYTES ||
        (mode == ENC_JPEG && len > JPEG_MAX_SCAN) ||
        (uint32_t)x + w > WS_W || (uint32_t)y + h > WS_H) {
      g_dropReason = DROP_BAD_STRIP;
      return false;
    }

    // As on the CYD: a panel that falls behind skips a strip (read and thrown away) instead
    // of dropping the link, and asks for a repair afterwards.
    int8_t slot = -1;
    if (xQueueReceive(freeQ, &slot, pdMS_TO_TICKS(300)) != pdTRUE) {
      if (!readExact(scratch, len)) return false;
      skipped = true;
      continue;
    }

    if (mode == ENC_JPEG) {
      uint8_t* b = pool[slot];
      if (!readExact(b + JPEG_HDR_RESERVE, len)) { xQueueSend(freeQ, &slot, 0); return false; }
      int off = jpegAssemble(b, w, h, len);
      if (off < 0) { xQueueSend(freeQ, &slot, 0); skipped = true; continue; }
      StripJob job = { x, y, w, h, JOB_JPEG, slot, seq, (uint16_t)off,
                       (uint16_t)(JPEG_HDR_RESERVE - off + len + 2) };
      xQueueSend(drawQ, &job, portMAX_DELAY);
      continue;
    }

    if (mode == ENC_RAW) {
      if (len != px * 2 || !readExact(pool[slot], len)) { xQueueSend(freeQ, &slot, 0); return false; }
    } else {
      if (!readExact(scratch, len)) { xQueueSend(freeQ, &slot, 0); return false; }
      decodeStrip(mode, scratch, len, pool[slot], px);
    }
    StripJob job = { x, y, w, h, JOB_STRIP, slot, seq };
    xQueueSend(drawQ, &job, portMAX_DELAY);
  }

  StripJob end = { 0, 0, 0, 0, JOB_FRAME_END, -1, seq };
  xQueueSend(drawQ, &end, portMAX_DELAY);

  if (skipped) {
    uint32_t now = millis();
    if (now - lastRefreshRequest > 3000) {
      lastRefreshRequest = now;
      linkRequestFullRefresh();
    }
  }
  return true;
}

// The overlay's buffers, made the first time (PSRAM: 4 x 160 KB).
static bool ovAlloc() {
  if (g_ovPix[0]) return true;
  const size_t n = (size_t)OV_MAX_W * OV_MAX_H * 2;
  for (int i = 0; i < 2; i++) {
    g_ovPix[i]   = (uint16_t*)heap_caps_malloc(n, MALLOC_CAP_SPIRAM | MALLOC_CAP_8BIT);
    g_ovUnder[i] = (uint16_t*)heap_caps_malloc(n, MALLOC_CAP_SPIRAM | MALLOC_CAP_8BIT);
  }
  if (g_ovPix[0] && g_ovPix[1] && g_ovUnder[0] && g_ovUnder[1]) return true;
  for (int i = 0; i < 2; i++) {
    heap_caps_free(g_ovPix[i]);
    heap_caps_free(g_ovUnder[i]);
    g_ovPix[i] = g_ovUnder[i] = nullptr;
  }
  return false;
}

// A new overlay (w 0: none) from the len bytes of runs in g_ovRle. It is unpacked into the spare buffers, what it
// will hide taken from the old one's copy where that was, else from the screen; then the screen goes from the old
// to the new in one pass - the bubble's pixel, else what is under it -, so nothing blinks. The same picture in the
// same place (the server sends it again now and then): nothing to do.
static void ovSet(int16_t x, int16_t y, uint16_t w, uint16_t h, uint32_t len) {
  if (w && !ovAlloc()) w = 0;
  const OvRect o = g_ov;
  const uint8_t nc = g_ovCur ^ 1;
  uint16_t* np = g_ovPix[nc];
  if (w) {
    const uint32_t total = (uint32_t)w * h;
    uint32_t i = 0, p = 0;
    while (p + 2 <= len && i < total) {
      const uint16_t c = rdU16(g_ovRle + p);
      p += 2;
      uint32_t n = c & 0x7FFF;
      uint16_t v = OV_KEY;
      if (!(c & 0x8000)) {
        if (p + 2 > len) break;
        v = rdU16(g_ovRle + p);
        p += 2;
      }
      if (n > total - i) n = total - i;
      for (uint32_t j = 0; j < n; j++) np[i++] = v;
    }
    if (i != total) w = 0;   // a broken picture: none rather than part of one
  }
  if (!w && !o.w) return;
  if (w && o.w && o.x == x && o.y == y && o.w == (int16_t)w && o.h == (int16_t)h &&
      memcmp(np, g_ovPix[g_ovCur], (size_t)w * h * 2) == 0) return;
  uint16_t* nu = g_ovUnder[nc];
  const uint16_t* ou = g_ovUnder[g_ovCur];
  auto inOld = [&](int gx, int gy) { return o.w && gx >= o.x && gx < o.x + o.w && gy >= o.y && gy < o.y + o.h; };
  xSemaphoreTake(g_fbLock, portMAX_DELAY);
  uint8_t bs[2] = { s_fbShown, s_fbAsked };
  for (int r = 0; r < (int)h && w; r++) {
    const int gy = y + r;
    const uint16_t* f = s_fbs[bs[0]] + (uint32_t)(gy + g_mirrorPhys) * LCD_W;
    for (int c = 0; c < (int)w; c++) {
      const int gx = x + c;
      nu[r * w + c] = inOld(gx, gy) ? ou[(gy - o.y) * o.w + gx - o.x] : f[gx];
    }
  }
  // The old and the new rectangle together, where the panel draws itself (elsewhere: the tiles).
  int ux0 = 10000, uy0 = 10000, ux1 = -1, uy1 = -1;
  if (o.w) { ux0 = o.x; uy0 = o.y; ux1 = o.x + o.w; uy1 = o.y + o.h; }
  if (w) {
    if (x < ux0) ux0 = x;
    if (y < uy0) uy0 = y;
    if (x + (int)w > ux1) ux1 = x + w;
    if (y + (int)h > uy1) uy1 = y + h;
  }
  const uint32_t now = millis();
  for (int s = 0; s < WF_SLOTS; s++) {
    const WfRect& R = g_wf[s];
    if (!R.lastMs || now - R.lastMs >= 3000) continue;
    const int x0 = R.x > ux0 ? R.x : ux0, x1 = R.x + R.w < ux1 ? R.x + R.w : ux1;
    const int y0 = R.y > uy0 ? R.y : uy0, y1 = R.y + R.h < uy1 ? R.y + R.h : uy1;
    for (int gy = y0; gy < y1; gy++)
      for (int gx = x0; gx < x1; gx++) {
        const bool inNew = w && gx >= x && gx < x + (int)w && gy >= y && gy < y + (int)h;
        uint16_t v;
        if (inNew) {
          const int32_t i = (int32_t)(gy - y) * w + gx - x;
          v = np[i] != OV_KEY ? np[i] : nu[i];
        } else if (inOld(gx, gy)) v = ou[(gy - o.y) * o.w + gx - o.x];
        else continue;
        for (int k = 0; k < (bs[1] != bs[0] ? 2 : 1); k++) s_fbs[bs[k]][(uint32_t)(gy + g_mirrorPhys) * LCD_W + gx] = v;
      }
  }
  fbUntracked();
  g_ov = { x, y, (int16_t)w, (int16_t)h };
  g_ovCur = nc;
  xSemaphoreGive(g_fbLock);
}

// Where the panel draws waterfalls (and their spectrum lines and bubbles) itself: the scanner screen and (13.12, user:
// "wodospad audio przycina, mógłby chodzić płynnie") the APRS screen's audio waterfalls; never in portrait.
static inline bool wfScreen() {
  return !g_scanMode && (g_screen == 1 || g_screen == 6) && !g_rot90 && !(g_wfWait && millis() - g_wfWaitFrom < 3000);
}

static bool handleServerMessage() {
  uint8_t type;
  if (!readExact(&type, 1)) return false;
  g_wfGen = g_ovForget;   // a forget from now on: this message's drawing is off (wfGone, 5.12)
  ovCheck();   // the overlay goes when the rectangles were forgotten (4.12)
  switch (type) {
    case MSG_FRAME:
      return handleFrame();

    case MSG_CONFIG: {
      uint8_t b[7];
      if (!readExact(b, sizeof(b))) return false;
      g_serverTouch = (b[6] & CONFIG_FLAG_TOUCH) != 0;
      if (!g_serverTouch) Serial.println("[dotyk] serwer nie przyjmuje dotyku (stary serwer?)");
#if !WS_NO_UDP
      if ((b[6] & CONFIG_FLAG_UDP) && g_udpReady) {
        const uint8_t m[3] = { MSG_UDPHELLO, UDP_DEVICE_PORT & 0xFF, UDP_DEVICE_PORT >> 8 };
        txRaw(m, sizeof(m));
      }
#endif
      return true;
    }

    case MSG_TRANSPORT: {
      uint8_t b[5];
      if (!readExact(b, sizeof(b))) return false;
#if !WS_NO_UDP
      if (b[0] == 1 && g_udpReady) {
        g_udpServerIp   = (uint32_t)client.remoteIP();
        g_udpServerPort = rdU16(b + 3);
        g_rxMaxGapMs    = 0;
        g_tileSeqReset  = true;
        __sync_synchronize();
        g_udpSession    = rdU16(b + 1);
        Serial.printf("[udp] piksele przez UDP, sesja %u\n", (unsigned)g_udpSession);
      } else {
        g_udpSession = 0;
        Serial.println("[udp] piksele przez TCP");
      }
#endif
      return true;
    }

    case MSG_OPTACK: {
      uint8_t b[3];
      if (!readExact(b, sizeof(b))) return false;
      int16_t v = (int16_t)rdU16(b + 1);
      switch (b[0]) {
        // In force now, not written to flash: the server keeps these and sends them on every
        // connect (27.11: each flash write blanked the picture for a moment - "ekran mruga").
        // The bar follows contrast, gamma, brightness.
        case OPT_CONTRAST:   if (g_set.contrast != v) { g_set.contrast = v; g_barRepaint = true; } break;
        case OPT_GAMMA:      if (g_set.gamma != v) { g_set.gamma = v; g_barRepaint = true; } break;
        case OPT_SHARPEN:    g_set.sharpen = (uint8_t)v; break;
        case OPT_BRIGHTNESS: if (g_brightPct != v) { g_brightPct = constrain(v, 10, 100); g_barRepaint = true; } break;
        case OPT_SCALE_MODE: g_set.scaleMode = (uint8_t)v;  break;
        case OPT_SRC_RES:    g_set.srcRes    = (uint8_t)v;  break;
        case OPT_DITHER:     g_set.dither    = (uint8_t)v;  break;
        case OPT_ZOOM:       g_zoom100 = (uint16_t)(v < 100 ? 100 : v); g_barDirty = true; g_barBtnDirty = true; break;
        case OPT_VIEWMODE:   g_viewWindow = v != 0; g_barBtnDirty = true; break;
        // Light / dark for the whole panel: the bar is repainted in its other colours.
        case OPT_DARK:       if (g_dark != (v != 0)) { g_dark = v != 0; g_barRepaint = true; } g_barDarkDirty = true; break;
        case OPT_MUTEALL:    g_muteAll = v != 0; g_barMuteDirty = true; break;
        case OPT_ROTATE:     g_rotWant = (uint8_t)(v == 2 ? 2 : v == 1 ? 1 : 0); break;
        case OPT_AUTOOFF:    g_autoOffMin = (uint16_t)(v < 0 ? 0 : v); break;
        // The settings screen on the server changed one of the panel's own settings.
        case OPT_TOUCH_MODE: if (g_set.mouse != (v != 0)) { g_set.mouse = v != 0; settingsSave(); } break;
        case OPT_STATS:      if (g_set.stats != (v != 0)) { g_set.stats = v != 0; g_barDirty = true; settingsSave(); } break;
        // The server's mark: what follows is for screen v (13.12, see g_wfWait).
        case OPT_SCREEN:
          g_screenMarks = true;
          if (g_wfWait && v == (int16_t)g_screen) {
            const uint32_t w = millis() - g_wfWaitFrom;
            if (w > g_wfWaitMaxMs) g_wfWaitMaxMs = w;
            g_wfWait = false;
          }
          break;
      }
      return true;
    }

    case MSG_JPEGTABLES: {
      uint8_t b[2];
      if (!readExact(b, sizeof(b))) return false;
      uint16_t n = rdU16(b);
      if (n > sizeof(g_jpgTables)) { g_dropReason = DROP_BAD_TABLES; return false; }
      if (!readExact(g_jpgTables, n)) return false;
      g_jpgTablesLen = n;
      return true;
    }

    case MSG_WFLINE: {
      // The scanner screen's waterfall, scrolled here: everything in the rectangle one row down,
      // the new row on top. Sent as tiles, a waterfall that moves every line was the whole
      // rectangle again each time (27.11: a few frames a second); a row is 1 KB.
      uint8_t b[8];
      if (!readExact(b, sizeof(b))) return false;
      uint16_t x = rdU16(b), y = rdU16(b + 2), w = rdU16(b + 4), h = rdU16(b + 6);
      // The height's top bit (2.12): clear the rectangle first - the scanner's lupa now shows
      // another radio, zoom or place, and the old rows would stand there in another scale.
      const bool clearFirst = (h & 0x8000) != 0;
      h &= 0x7FFF;
      static uint16_t row[WS_W];
      if (w == 0 || w > WS_W || h == 0 || (uint32_t)x + w > WS_W || (uint32_t)y + h > WS_H) {
        g_dropReason = DROP_BAD_STRIP;
        return false;
      }
      if (!readExact((uint8_t*)row, (size_t)w * 2)) return false;
      if (!wfScreen()) return true;   // only on the scanner and APRS screens, not in portrait
      wfScrollIn(x, y, w, h, clearFirst, row);
      return true;
    }

    case MSG_WFLUT: {
      // A coded waterfall's colours (3.12): kept, and the waterfall drawn again with them at once.
      uint8_t b[4];
      if (!readExact(b, sizeof(b))) return false;
      if (!readExact((uint8_t*)g_wcRgb, 512)) return false;
      // y's top bit (3.12): a store not on show - its table only kept, nothing drawn.
      const bool keepOnly = (rdU16(b + 2) & 0x8000) != 0;
      xSemaphoreTake(g_wcMux, portMAX_DELAY);
      WfCodes* c = wcSlot(rdU16(b), rdU16(b + 2) & 0x7FFF, 0, 0);
      if (!c) { xSemaphoreGive(g_wcMux); return true; }
      memcpy(c->lut, g_wcRgb, 512);
      if (keepOnly || !wfScreen() || !c->buf) { xSemaphoreGive(g_wcMux); return true; }
      const uint16_t cx = c->x & WF_X_MASK;
      const uint16_t rx = g_rot180 ? WS_W - cx - c->w : cx, ry = g_rot180 ? WS_H - c->y - c->h : c->y;
      // Only while on show (elsewhere the tiles own those pixels); the APRS screen's: shown again by the presenter.
      if (wfLive(rx, ry)) { if (wfqScreen()) g_wfqRedraw = c; else wcRedraw(*c); }
      xSemaphoreGive(g_wcMux);
      return true;
    }

    case MSG_WFLINE8: {
      // A coded waterfall's new top row (3.12): kept, and scrolled in through its colours.
      uint8_t b[8];
      if (!readExact(b, sizeof(b))) return false;
      uint16_t x = rdU16(b), y = rdU16(b + 2), w = rdU16(b + 4), h = rdU16(b + 6);
      const bool clearFirst = (h & 0x8000) != 0;
      const bool storeOnly = (h & 0x4000) != 0;   // a waterfall not on show, kept current (3.12)
      h &= 0x3FFF;
      const uint16_t dx = x & WF_X_MASK;           // x carries the store's tag; drawn here
      uint8_t* codes = g_wcCodes;
      uint16_t* rgb = g_wcRgb;
      if (w == 0 || w > WS_W || h == 0 || (uint32_t)dx + w > WS_W || (uint32_t)y + h > WS_H) {
        g_dropReason = DROP_BAD_STRIP;
        return false;
      }
      if (!readExact(codes, w)) return false;
      if (!wfScreen()) return true;
      const uint16_t rx = g_rot180 ? WS_W - dx - w : dx, ry = g_rot180 ? WS_H - y - h : y;
      if (!storeOnly && wfqScreen()) {
        // The APRS screen: into the queue, shown at an even pace by wfPresentTask (13.12). How evenly they come here
        // (/api/state "wf").
        const uint32_t nowMs = millis();
        if (g_wfLastMs) {
          const uint32_t gap = nowMs - g_wfLastMs;
          if (gap > g_wfGapMax) g_wfGapMax = gap;
          if (gap > 90) g_wfGapsLate = g_wfGapsLate + 1;
        }
        g_wfLastMs = nowMs;
        g_wfRows = g_wfRows + 1;
        const uint32_t t = g_wfqTail;
        if (t - g_wfqHead < WFQ_N) {   // full (the presenter stuck): the row is left out
          memcpy(g_wfqCodes + (t % WFQ_N) * WS_W, codes, w);
          g_wfq[t % WFQ_N] = { x, y, w, h, g_wfGen, clearFirst };
          __sync_synchronize();   // the row in before it is counted
          g_wfqTail = t + 1;
        }
        wfNote(rx, ry, w, h);   // the tiles stay out of it meanwhile
        return true;
      }
      xSemaphoreTake(g_wcMux, portMAX_DELAY);
      WfCodes* c = wcSlot(x, y, w, h);
      if (!c) { xSemaphoreGive(g_wcMux); return true; }
      if (clearFirst) memset(c->buf, 0, (size_t)w * h);
      c->top = (uint16_t)((c->top + h - 1) % h);
      memcpy(c->buf + (uint32_t)c->top * w, codes, w);
      if (storeOnly) { xSemaphoreGive(g_wcMux); return true; }
      const uint32_t tDraw = micros();
      if (!clearFirst && !wfLive(rx, ry)) {
        // Back on show after a pause: its history as it was (with this row on top), not a black start.
        wcRedraw(*c);
        wfNote(rx, ry, w, h);
      } else {
        wcRow(*c, codes, rgb, false);   // wfScrollIn turns it itself when upside down
        wfScrollIn(dx, y, w, h, clearFirst, rgb);
      }
      xSemaphoreGive(g_wcMux);
      const uint32_t dt = micros() - tDraw;
      if (dt > g_wfDrawMax) g_wfDrawMax = dt;
      g_wfDrawSum = g_wfDrawSum + dt;
      return true;
    }

    case MSG_WFIMAGE8: {
      // A whole coded waterfall (3.12): read in full first, then drawn at once - no crawl down the screen.
      uint8_t b[8];
      if (!readExact(b, sizeof(b))) return false;
      uint16_t x = rdU16(b), y = rdU16(b + 2), w = rdU16(b + 4), h = rdU16(b + 6);
      const bool storeOnly = (h & 0x4000) != 0;
      h &= 0x3FFF;
      const uint16_t dx = x & WF_X_MASK;
      if (w == 0 || w > WS_W || h == 0 || (uint32_t)dx + w > WS_W || (uint32_t)y + h > WS_H) {
        g_dropReason = DROP_BAD_STRIP;
        return false;
      }
      xSemaphoreTake(g_wcMux, portMAX_DELAY);
      WfCodes* c = wcSlot(x, y, w, h);
      if (!c) {   // no memory: read it past
        xSemaphoreGive(g_wcMux);
        for (uint16_t r = 0; r < h; r++) if (!readExact(g_wcCodes, w)) return false;
        return true;
      }
      // Row by row: readExact gives each read 4 s, and the whole picture is up to 288 KB.
      for (uint16_t r = 0; r < h; r++)
        if (!readExact(c->buf + (uint32_t)r * w, w)) { xSemaphoreGive(g_wcMux); return false; }
      c->top = 0;
      c->tview = false;
      if (storeOnly || !wfScreen()) { xSemaphoreGive(g_wcMux); return true; }
      // The rows queued before this picture are in it already (the server sends it with its newest row).
      if (wfqScreen()) { g_wfqHead = g_wfqTail; g_wfqRedraw = c; } else wcRedraw(*c);
      xSemaphoreGive(g_wcMux);
      wfNote(g_rot180 ? WS_W - dx - w : dx, g_rot180 ? WS_H - y - h : y, w, h);
      return true;
    }

    case MSG_WFIMAGE: {
      // A whole waterfall at once (2.12): the scanner's lupa drawn again from the server's history
      // when it opens, changes radio or zooms, instead of starting empty. Its rows then scroll on as
      // MSG_WFLINE. Same rules as a row: only on the scanner screen, not in portrait; upside down
      // the rectangle at the other corner, each row backwards, the newest at the screen's bottom.
      uint8_t b[8];
      if (!readExact(b, sizeof(b))) return false;
      uint16_t x = rdU16(b), y = rdU16(b + 2), w = rdU16(b + 4), h = rdU16(b + 6);
      static uint16_t irow[WS_W];
      if (w == 0 || w > WS_W || h == 0 || (uint32_t)x + w > WS_W || (uint32_t)y + h > WS_H) {
        g_dropReason = DROP_BAD_STRIP;
        return false;
      }
      bool show = wfScreen();
      const bool up = g_rot180;
      const uint16_t rx = up ? WS_W - x - w : x, ry = up ? WS_H - y - h : y;
      for (uint16_t r = 0; r < h; r++) {
        if (!readExact((uint8_t*)irow, (size_t)w * 2)) return false;
        if (!show) continue;
        if (up)
          for (int i = 0, j = w - 1; i < j; i++, j--) { uint16_t t = irow[i]; irow[i] = irow[j]; irow[j] = t; }
        const uint16_t dy = up ? h - 1 - r : r;
        xSemaphoreTake(g_fbLock, portMAX_DELAY);
        // The screen changed meanwhile (5.12): the rest is only read past.
        if (wfGone()) { xSemaphoreGive(g_fbLock); show = false; continue; }
        uint8_t bs[2] = { s_fbShown, s_fbAsked };
        for (int k = 0; k < (bs[1] != bs[0] ? 2 : 1); k++)
          ovRow(s_fbs[bs[k]], rx, ry + dy, w, irow);   // under the scanner's bubble, if one is there (4.12)
        xSemaphoreGive(g_fbLock);
      }
      if (show) {
        xSemaphoreTake(g_fbLock, portMAX_DELAY);
        fbUntracked();
        xSemaphoreGive(g_fbLock);
        wfNote(rx, ry, w, h);
      }
      return true;
    }

    case MSG_SPECLINE: {
      // A spectrum line drawn here (3.12): rectangle, colours (line, gradient top / bottom, grid), grid rows,
      // upright marks, then the line's row per column (u16, 0xFFFF none). Only what moved is drawn again.
      uint8_t b[21];
      if (!readExact(b, sizeof(b))) return false;
      const uint16_t x = rdU16(b), y = rdU16(b + 2), w = rdU16(b + 4), h = rdU16(b + 6);
      const uint8_t nGrid = b[20];
      if (w == 0 || w > WS_W || h == 0 || (uint32_t)x + w > WS_W || (uint32_t)y + h > WS_H || nGrid > SPEC_MAX_GRID) {
        g_dropReason = DROP_BAD_STRIP;
        return false;
      }
      uint8_t gbuf[2 * SPEC_MAX_GRID], nMarks;
      if (nGrid && !readExact(gbuf, 2 * nGrid)) return false;
      if (!readExact(&nMarks, 1)) return false;
      if (nMarks > SPEC_MAX_MARKS) { g_dropReason = DROP_BAD_STRIP; return false; }
      uint8_t mbuf[6 * SPEC_MAX_MARKS];
      if (nMarks && !readExact(mbuf, 6 * nMarks)) return false;
      uint16_t* ly = g_wcRgb;   // the network task's scratch row, little-endian as sent
      if (!readExact((uint8_t*)ly, (size_t)w * 2)) return false;
      if (!wfScreen()) return true;
      SpecLine* s = specSlot(x, y, w, h);
      if (!s) return true;
      // The same background as on the glass: only the line moves, and the marks that moved get their columns
      // redrawn whole (specMarkCols); a new background (levels, grid, colours): all of it again.
      bool same = s->valid && memcmp(s->rgb, b + 8, 12) == 0 && s->nGrid == nGrid && s->nMarks == nMarks;
      for (uint8_t g = 0; same && g < nGrid; g++) same = s->gy[g] == rdU16(gbuf + 2 * g);
      bool marksSame = same;
      for (uint8_t m = 0; marksSame && m < nMarks; m++)
        marksSame = s->mx[m] == rdU16(mbuf + 6 * m) && memcmp(s->mrgb[m], mbuf + 6 * m + 2, 3) == 0 && s->mw[m] == mbuf[6 * m + 5];
      uint16_t oldX[SPEC_MAX_MARKS];
      uint8_t oldW[SPEC_MAX_MARKS];
      const uint8_t oldN = s->valid ? s->nMarks : 0;
      for (uint8_t m = 0; m < oldN; m++) { oldX[m] = s->mx[m]; oldW[m] = s->mw[m]; }
      memcpy(s->rgb, b + 8, 12);
      s->nGrid = nGrid;
      for (uint8_t g = 0; g < nGrid; g++) s->gy[g] = rdU16(gbuf + 2 * g);
      s->nMarks = nMarks;
      for (uint8_t m = 0; m < nMarks; m++) {
        s->mx[m] = rdU16(mbuf + 6 * m);
        memcpy(s->mrgb[m], mbuf + 6 * m + 2, 3);
        s->mw[m] = mbuf[6 * m + 5];
      }
      const uint16_t rx = g_rot180 ? WS_W - x - w : x, ry = g_rot180 ? WS_H - y - h : y;
      if (!wfLive(rx, ry)) same = false;   // the tiles may have painted there meanwhile
      specDraw(*s, ly, !same);
      if (same && !marksSame) specMarkCols(*s, oldX, oldW, oldN);
      s->valid = true;
      wfNote(rx, ry, w, h);
      return true;
    }

    case MSG_WFRESET:
      // The server changed the scanner's layout (lupa on / off, its view): the waterfall rectangles of the
      // old layout stop keeping the tiles out now, not 3 s from now (3.12: the levels bar and the spectrum
      // beside / above the lupa stayed wrong until then, and a second whole picture was sent for it).
      wfForget();
      return true;

    case MSG_OVERLAY: {
      // The scanner cards' bubbles over this panel's own spectrum lines and waterfalls (4.12): see ovSet.
      uint8_t b[12];
      if (!readExact(b, sizeof(b))) return false;
      const uint16_t x = rdU16(b), y = rdU16(b + 2), w = rdU16(b + 4), h = rdU16(b + 6);
      const uint32_t len = rdU32(b + 8);
      if (w > OV_MAX_W || h > OV_MAX_H || (w && !h) || (uint32_t)x + w > WS_W || (uint32_t)y + h > WS_H ||
          len > (uint32_t)OV_MAX_W * OV_MAX_H * 4) {
        g_dropReason = DROP_BAD_STRIP;
        return false;
      }
      if (len && g_ovRleCap < len) {
        heap_caps_free(g_ovRle);
        g_ovRle = (uint8_t*)heap_caps_malloc(len, MALLOC_CAP_SPIRAM | MALLOC_CAP_8BIT);
        g_ovRleCap = g_ovRle ? len : 0;
      }
      if (len && !g_ovRle) {   // no memory: read it past, no bubble here
        uint8_t skip[256];
        for (uint32_t left = len; left; ) {
          const uint32_t k = left < sizeof(skip) ? left : sizeof(skip);
          if (!readExact(skip, k)) return false;
          left -= k;
        }
        return true;
      }
      if (len && !readExact(g_ovRle, len)) return false;
      if (!wfScreen()) return true;
      ovSet((int16_t)x, (int16_t)y, w, h, len);
      return true;
    }

    case MSG_WFVIEW: {
      // Two fingers zooming the lupa (3.12): its kept codes shown stretched at once, many times a second,
      // instead of waiting for a whole new picture from the server; that comes when the fingers lift.
      uint8_t b[12];
      if (!readExact(b, sizeof(b))) return false;
      xSemaphoreTake(g_wcMux, portMAX_DELAY);
      WfCodes* c = wcSlot(rdU16(b), rdU16(b + 2), 0, 0);
      xSemaphoreGive(g_wcMux);
      if (!c || !c->buf || !c->w) return true;
      const int32_t a = (int32_t)rdU32(b + 4), t = (int32_t)rdU32(b + 8);
      if (!c->tidx) c->tidx = (uint16_t*)heap_caps_malloc(WS_W * 2, MALLOC_CAP_SPIRAM | MALLOC_CAP_8BIT);
      if (!c->tidx) return true;
      for (uint16_t i = 0; i < c->w; i++) {
        int32_t s = (a + (int32_t)i * t) >> 16;
        c->tidx[i] = (s >= 0 && s < (int32_t)c->w) ? (uint16_t)s : 0xFFFF;
      }
      c->tview = true;
      if (!wfScreen()) return true;
      wcRedraw(*c);
      const uint16_t vx = c->x & WF_X_MASK;
      wfNote(g_rot180 ? WS_W - vx - c->w : vx, g_rot180 ? WS_H - c->y - c->h : c->y, c->w, c->h);
      return true;
    }

    case MSG_FILMTABLES: {
      uint8_t b[2];
      if (!readExact(b, sizeof(b))) return false;
      uint16_t n = rdU16(b);
      if (n > sizeof(g_filmTables)) { g_dropReason = DROP_BAD_TABLES; return false; }
      // A film decoder copying these right now would copy half of each: none of them uses the
      // set while its length is 0 (a band fails, the next frame brings it again).
      g_filmTablesLen = 0;
      if (!readExact(g_filmTables, n)) return false;
      g_filmTablesLen = n;
      return true;
    }

    case MSG_SCAN: {
      uint8_t b[1 + SCAN_RADIOS * SCAN_REC_BYTES];
      if (!readExact(b, sizeof(b))) return false;
      ScanRadio in[SCAN_RADIOS];
      for (int i = 0; i < SCAN_RADIOS; i++) {
        const uint8_t* r = b + 1 + i * SCAN_REC_BYTES;
        in[i].state = r[0];
        in[i].dbm   = (int16_t)rdU16(r + 1);
        memcpy(in[i].name, r + 3, SCAN_NAME_BYTES);
        in[i].name[SCAN_NAME_BYTES] = 0;
        memcpy(in[i].freq, r + 3 + SCAN_NAME_BYTES, SCAN_FREQ_BYTES);
        in[i].freq[SCAN_FREQ_BYTES] = 0;
      }
      portENTER_CRITICAL(&g_scanMux);
      memcpy(g_scanIn, in, sizeof(in));
      portEXIT_CRITICAL(&g_scanMux);
      g_scanFlags = b[0];
      g_scanRxMs = millis();
      return true;
    }

    case MSG_SCANPOP: {
      uint8_t open;
      if (!readExact(&open, 1)) return false;
      // The server says when; drawTask holds an opening back while a finger is on the mirror.
      portENTER_CRITICAL(&g_scanMux);
      if (open && !g_scanMode && g_set.scanPop) {
        g_scanAuto = true;
        g_scanToggle = true;
      } else if (!open && g_scanAuto) {
        // Closes the page it opened - or cancels an opening still held back.
        g_scanToggle = g_scanMode;
        if (!g_scanMode) g_scanAuto = false;
      }
      portEXIT_CRITICAL(&g_scanMux);
      return true;
    }

    case MSG_TEXT: {
      uint8_t b[2];
      if (!readExact(b, sizeof(b))) return false;
      uint16_t n = rdU16(b);
      if (n > 256) { g_dropReason = DROP_BAD_TEXT; return false; }
      static char msg[257];
      if (!readExact((uint8_t*)msg, n)) return false;
      msg[n] = 0;
      Serial.printf("[serwer] %s\n", msg);
      if (g_stats.framesDrawn == 0) {
        char* bar = strchr(msg, '|');
        if (bar) {
          *bar = 0;
          snprintf(g_serverTextL1, sizeof(g_serverTextL1), "%s", msg);
          snprintf(g_serverTextL2, sizeof(g_serverTextL2), "%s", bar + 1);
        } else {
          snprintf(g_serverTextL1, sizeof(g_serverTextL1), "%s", msg);
          g_serverTextL2[0] = 0;
        }
        g_showServerText = true;
      }
      return true;
    }

    default:
      g_dropReason = DROP_BAD_TYPE;
      return false;
  }
}

// Finds the server by broadcast, as the CYD does - with its own question and answer, so a CYD
// server on the same network never answers this panel (nor this panel's server a CYD).
static bool discoverServer(IPAddress& out) {
  WiFiUDP udp;
  if (!udp.begin(0)) return false;
  const char* probe = "WSMON?";
  for (int attempt = 0; attempt < 6; attempt++) {
    udp.beginPacket(IPAddress(255, 255, 255, 255), PROTO_PORT - 1);
    udp.write((const uint8_t*)probe, strlen(probe));
    udp.endPacket();
    uint32_t until = millis() + 500;
    while ((int32_t)(millis() - until) < 0) {
      if (udp.parsePacket() > 0) {
        char buf[32] = {0};
        int n = udp.read(buf, sizeof(buf) - 1);
        if (n >= 6 && strncmp(buf, "WSMON!", 6) == 0) {
          out = udp.remoteIP();
          udp.stop();
          return true;
        }
      }
      vTaskDelay(pdMS_TO_TICKS(10));
    }
  }
  udp.stop();
  return false;
}

static void netTask(void*) {
  uint32_t wifiDownSince = 0;
  uint32_t lastKick = 0;
  uint32_t pendingDiagMs = 0;
  IPAddress lastGoodHost;
  bool      haveLastGoodHost = false;
  uint32_t sessionStartMs = 0;
  uint8_t  lastDropReason = DROP_NONE;
  int      shortSessionStreak = 0;
  const uint32_t ShortSessionMs = 8000;
  const int ReportStreak = 3;
  bool     pendingRejoinDiag = false;
  uint32_t lastRejoin = 0;          // the last self-healing WiFi rejoin (millis)
  uint32_t episodeRejoins = 0;      // rejoins since the last session
  bool     selfRestartReported = false;
  bool     brownReported = false;
  g_noServerSince = millis();

  for (;;) {
    // Diagnostics with WiFi off or the link paused must not count as "no server".
    if (g_dbg & (1 | 16)) { g_noServerSince = millis(); vTaskDelay(pdMS_TO_TICKS(200)); continue; }
    if (g_noServerSince == 0) g_noServerSince = millis();
    uint32_t withoutServer = millis() - g_noServerSince;
    if (withoutServer >= RESTART_AFTER_MS && !g_otaActive) {
      Serial.printf("brak serwera od %lu ms - restart panelu\n", (unsigned long)withoutServer);
      s_rtcMagic = RTC_MAGIC;
      s_rtcSelfRestartMs = withoutServer;
      s_rtcRejoins = g_wifiRejoins;
      vTaskDelay(pdMS_TO_TICKS(200));
      ESP.restart();
    }
    if (WiFi.status() != WL_CONNECTED) {
      if (g_stats.connected) Serial.println("WiFi stracone");
      g_stats.connected = false;
      g_barDirty = true;
      uint32_t now = millis();
      if (wifiDownSince == 0) wifiDownSince = now;
      if (now - lastKick > 4000) {
        lastKick = now;
        Serial.printf("WiFi polaczenie utracone od %lu ms, wznawiam\n", now - wifiDownSince);
        WiFi.reconnect();
      }
      vTaskDelay(pdMS_TO_TICKS(500));
      continue;
    }
    if (wifiDownSince != 0) {
      pendingDiagMs = millis() - wifiDownSince;
      Serial.printf("WiFi odzyskane po %lu ms\n", pendingDiagMs);
      wifiDownSince = 0;
      WiFi.setTxPower(g_txPower);   // a new association resets the limit
    }

    // WiFi says "connected" but the server has not been reachable for 30 s: leave the AP and join
    // it again (fresh association and DHCP). The WiFi-down branch above takes it from there.
    if (withoutServer >= REJOIN_AFTER_MS && (lastRejoin == 0 || millis() - lastRejoin >= REJOIN_EVERY_MS)) {
      lastRejoin = millis();
      g_wifiRejoins = g_wifiRejoins + 1;
      episodeRejoins++;
      Serial.printf("brak serwera od %lu ms mimo WiFi - lacze WiFi od nowa\n", (unsigned long)withoutServer);
      WiFi.disconnect();
      vTaskDelay(pdMS_TO_TICKS(300));
      WiFi.begin(g_set.ssid, g_set.pass);
      WiFi.setTxPower(g_txPower);
      vTaskDelay(pdMS_TO_TICKS(500));
      continue;
    }

    IPAddress host;
    if (strlen(g_set.host) > 0) {
      if (!host.fromString(g_set.host)) { vTaskDelay(pdMS_TO_TICKS(2000)); continue; }
    } else if (haveLastGoodHost) {
      host = lastGoodHost;
    } else if (!discoverServer(host)) {
      vTaskDelay(pdMS_TO_TICKS(1000));
      continue;
    }

    Serial.printf("lacze z %s:%d\n", host.toString().c_str(), PROTO_PORT);
    if (!client.connect(host, PROTO_PORT, 3000)) {
      haveLastGoodHost = false;
      vTaskDelay(pdMS_TO_TICKS(1000));
      continue;
    }
    lastGoodHost = host;
    haveLastGoodHost = true;
    snprintf(g_serverIp, sizeof(g_serverIp), "%s", host.toString().c_str());
    client.setNoDelay(true);
    xQueueReset(upQ);
    g_serverTouch = false;   // until this session's CONFIG says otherwise
    wfForget();   // a new session paints everything again
    g_stats.connected = true;
    g_barDirty = true;
    sessionStartMs = millis();
    sendHello();
    if (lastDropReason != DROP_NONE) {
      sendDiag(REASON_LINK_DROP, lastDropReason);
      lastDropReason = DROP_NONE;
    }
    if (pendingDiagMs > 0) {
      sendDiag(g_lastWifiReason, pendingDiagMs);
      pendingDiagMs = 0;
    }
    if (pendingRejoinDiag) {
      sendDiag(REASON_SHORT_SESSIONS, ReportStreak);
      pendingRejoinDiag = false;
    }
    if (episodeRejoins > 0) sendDiag(REASON_WIFI_REJOIN, millis() - g_noServerSince);
    if (g_prevSelfRestartMs > 0 && !selfRestartReported) {
      sendDiag(REASON_SELF_RESTART, g_prevSelfRestartMs);
      selfRestartReported = true;
    }
    if (!brownReported) {
      brownReported = true;
      if (g_brownStreak > 0)
        sendDiag(REASON_BROWNOUTS, (g_brownStreak & 0xFF) | ((g_brownStage & 0xFF) << 8) | ((g_brownWaitS & 0xFFFF) << 16));
      // A start that got this far ends a streak of power dips; a gentle start gets its full WiFi back.
      s_rtcBrownStreak = 0;
      g_txPower = WIFI_TX_NORMAL;
    }
    // Every session: cheap, and it catches an association that reset the limit unnoticed.
    if (WiFi.getTxPower() != g_txPower) WiFi.setTxPower(g_txPower);
    bootStage(BOOT_SERVER);
    g_noServerSince = 0;
    episodeRejoins = 0;
    lastRejoin = 0;
    linkRequestFullRefresh();

    g_dropReason = DROP_NONE;
    while (client.connected()) {
      if (!handleServerMessage()) break;
    }
    lastDropReason = g_dropReason != DROP_NONE ? g_dropReason : DROP_PEER_CLOSED;
    client.stop();
    g_noServerSince = millis();
    g_stats.connected = false;
    g_serverTouch = false;
    g_barDirty = true;
#if !WS_NO_UDP
    g_udpSession = 0;
#endif
    Serial.printf("polaczenie zerwane, powod %u\n", lastDropReason);

    uint32_t sessionMs = millis() - sessionStartMs;
    if (sessionMs < ShortSessionMs) {
      if (++shortSessionStreak >= ReportStreak) {
        shortSessionStreak = 0;
        pendingRejoinDiag = true;
      }
    } else {
      shortSessionStreak = 0;
    }
  }
}

// ---------------------------------------------------------------- UDP receive task

#if !WS_NO_UDP
static void wrU16(uint8_t* p, uint16_t v) { p[0] = v & 0xFF; p[1] = v >> 8; }
static void wrU32(uint8_t* p, uint32_t v) {
  p[0] = v & 0xFF; p[1] = (v >> 8) & 0xFF; p[2] = (v >> 16) & 0xFF; p[3] = (v >> 24) & 0xFF;
}

static void udpSendAck(uint16_t session, uint32_t highest, uint32_t bitmap, uint8_t drops) {
  uint8_t a[DG_ACK_BYTES];
  a[0] = DG_ACK;
  a[1] = 0;
  wrU16(a + 2, session);
  wrU32(a + 4, highest);
  wrU32(a + 8, bitmap);
  wrU16(a + 12, g_stats.fps10);
  wrU16(a + 14, g_stats.blitMs);
  a[16] = (uint8_t)uxQueueMessagesWaiting(dgFreeQ);
  a[17] = drops;
  sockaddr_in to = {};
  to.sin_family      = AF_INET;
  to.sin_port        = htons(g_udpServerPort);
  to.sin_addr.s_addr = g_udpServerIp;
  sendto(udpSock, a, sizeof(a), 0, (sockaddr*)&to, sizeof(to));
}

// Receives datagrams into dgRing and acknowledges them - unchanged from the CYD.
static void udpRxTask(void*) {
  static uint8_t rx[1500];

  udpSock = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP);
  bool ok = udpSock >= 0;
  if (ok) {
    sockaddr_in me = {};
    me.sin_family      = AF_INET;
    me.sin_port        = htons(UDP_DEVICE_PORT);
    me.sin_addr.s_addr = htonl(INADDR_ANY);
    // 3 ms: held film bands waiting for a buffer are looked at every pass (filmHoldTick).
    timeval tv = { 0, 3000 };
    ok = bind(udpSock, (sockaddr*)&me, sizeof(me)) == 0 &&
         setsockopt(udpSock, SOL_SOCKET, SO_RCVTIMEO, &tv, sizeof(tv)) == 0;
  }
  if (!ok) {
    Serial.println("[udp] nie mozna otworzyc gniazda - zostaje TCP");
    if (udpSock >= 0) lwip_close(udpSock);
    vTaskDelete(nullptr);
    return;
  }
  g_udpReady = true;

  uint16_t session = 0;
  bool     any = false, gap = false;
  uint32_t highest = 0, bitmap = 0, lastAck = 0, lastRx = 0;
  uint8_t  pending = 0, drops = 0;

  for (;;) {
    sockaddr_in from;
    socklen_t   fromLen = sizeof(from);
    int n = recvfrom(udpSock, rx, sizeof(rx), 0, (sockaddr*)&from, &fromLen);
    uint32_t now = millis();
    filmHoldTick(now);

    uint16_t cur = g_udpSession;
    if (cur != session) {
      session = cur;
      any = gap = false;
      highest = bitmap = lastRx = 0;
      pending = drops = 0;
      if (g_filmReady) filmSessionReset();
      if (session != 0) udpSendAck(session, 0, 0, 0);
    }

    if (session != 0 && n >= DG_HDR_BYTES && (rx[0] == DG_DATA || rx[0] == DG_FILM) &&
        rdU16(rx + 2) == session && from.sin_addr.s_addr == g_udpServerIp) {
      uint32_t seq = rdU32(rx + 4);
      g_rxDgrams = g_rxDgrams + 1;
      g_stats.bytesIn += n;
      if (lastRx != 0) {
        uint32_t d = now - lastRx;
        if (d > g_rxMaxGapMs) g_rxMaxGapMs = d;
      }
      lastRx = now;

      bool dup = any && (seq == highest ||
                         ((int32_t)(highest - seq) > 0 && highest - seq - 1 < 32 &&
                          ((bitmap >> (highest - seq - 1)) & 1)));
      bool take = !dup;

      if (take && rx[0] == DG_FILM) {
        take = filmCollect(rx, n, seq);
        if (take && (rx[1] & DG_FLAG_FRAME_END)) {
          StripJob job = { session, 0, 0, 0, JOB_UFRAME_END, 0, seq, 0, 0 };
          xQueueSend(drawQ, &job, 0);
        }
        if (!take) {
          g_rxDrops = g_rxDrops + 1;
          if (drops < 255) drops++;
        }
      } else if (take && rx[8] != 0) {
        int8_t slot = -1;
        if (xQueueReceive(dgFreeQ, &slot, 0) != pdTRUE) {
          take = false;
        } else {
          memcpy(dgRing + (size_t)slot * DG_MAX_BYTES, rx, n);
          StripJob job = { session, 0, 0, 0, JOB_DGRAM, slot, seq, 0, (uint16_t)n };
          if (xQueueSend(drawQ, &job, 0) != pdTRUE) {
            xQueueSend(dgFreeQ, &slot, 0);
            take = false;
          }
        }
        if (!take) {
          g_rxDrops = g_rxDrops + 1;
          if (drops < 255) drops++;
        }
      }

      if (take) {
        if (!any) {
          highest = seq; bitmap = 0; any = true;
        } else if ((int32_t)(seq - highest) > 0) {
          uint32_t shift = seq - highest;
          if (shift > 1) gap = true;
          bitmap = shift > 32 ? 0 : ((shift == 32 ? 0 : bitmap << shift) | (1u << (shift - 1)));
          highest = seq;
        } else {
          uint32_t pos = highest - seq - 1;
          if (pos < 32) bitmap |= 1u << pos;
        }
        pending++;
      }
    }

    if (any && (gap || pending >= 4 || ((pending > 0 || drops > 0) && now - lastAck >= 16))) {
      udpSendAck(session, highest, bitmap, drops);
      pending = 0; gap = false; drops = 0; lastAck = now;
    }
  }
}
#endif

// ---------------------------------------------------------------- scanner page
//
// The whole glass: one block per radio, name above frequency and level, over one bar of
// buttons - the CYD's page at two and a half times the size, plus EKRAN, which goes back to the
// mirror (the CYD did that with a double tap, which here would be a double click in Windows).
#define SCAN_BLOCK_H   190
#define SCAN_BAR_Y     380
#define SCAN_BTN_H     (LCD_H - SCAN_BAR_Y)
#define SCAN_BTN_COUNT 5
#define SCAN_BTN_W     156
#define SCAN_BTN_STEP  161
#define SCAN_BTN_MUTE  2
#define SCAN_BTN_SCREEN 4
#define SCAN_MARGIN    6
#define SCAN_BTN_GREY  0x6B4D
#define SCAN_DIM_GREY  0x8410
#define SCAN_NAME_H    124
#define SCAN_LINE_Y    149
#define SCAN_TRACK_Y   176
#define SCAN_TRACK_H   10
#define SCAN_FREQ_W    520
#define SCAN_DBM_W     260
#define SCAN_OFF_RED   0x7000
#define SCAN_OFF_FREQ  0xFC10
#define SCAN_OFF_GREY  0xC618
#define SCAN_SLIDER_W  150
#define SCAN_SLIDER_STEP 10
#define SCAN_STALE_MS  3000
#define SCAN_FRAME_MS  40      // the sweep bar's step

static const char* const SCAN_BTN_TEXT[SCAN_BTN_COUNT] = { "START", "STOP", "MUTE", "NEXT", "EKRAN" };
static const uint8_t SCAN_BTN_CMD[SCAN_BTN_COUNT] = { SCAN_CMD_START, SCAN_CMD_STOP, SCAN_CMD_MUTE, SCAN_CMD_NEXT, 0 };

static const struct { const lgfx::IFont* font; uint8_t capH; float tall; } SCAN_NAME_FONTS[] = {
  { &fonts::DejaVu72, 51, 1.9f }, { &fonts::FreeSansBold24pt7b, 34, 1.8f },
  { &fonts::FreeSansBold18pt7b, 25, 1.6f }, { &fonts::FreeSansBold12pt7b, 17, 1.4f },
};
#define SCAN_NAME_WIDEST    2.4f
#define SCAN_NAME_NARROWEST 0.9f

static ScanRadio g_scanShown[SCAN_RADIOS];
static bool      g_scanSoundOffShown[SCAN_RADIOS];
static bool      g_scanRepaint = false;
static bool      g_scanMutedShown = false;
static int8_t    g_scanBtn = -1;
static bool      g_scanBlockDown = false;
static uint16_t  g_scanDownX = 0, g_scanDownY = 0;
static int16_t   g_scanSlider = 0;
static int8_t    g_scanSliderDir = 1;

static int16_t scanSliderNext() {
  int16_t next = g_scanSlider + g_scanSliderDir * SCAN_SLIDER_STEP;
  if (next < 0 || next > LCD_W - SCAN_SLIDER_W) {
    g_scanSliderDir = -g_scanSliderDir;
    next = g_scanSlider + g_scanSliderDir * SCAN_SLIDER_STEP;
  }
  return next;
}

static void scanSlide(int16_t y0, int16_t x, int16_t next, bool whole, uint16_t bg) {
  int16_t y = y0 + SCAN_TRACK_Y;
  if (whole) {
    gfx.fillRect(0, y, LCD_W, SCAN_TRACK_H, bg);
    gfx.fillRect(next, y, SCAN_SLIDER_W, SCAN_TRACK_H, TFT_CYAN);
  } else if (next > x) {
    gfx.fillRect(x, y, SCAN_SLIDER_STEP, SCAN_TRACK_H, bg);
    gfx.fillRect(x + SCAN_SLIDER_W, y, SCAN_SLIDER_STEP, SCAN_TRACK_H, TFT_CYAN);
  } else {
    gfx.fillRect(next + SCAN_SLIDER_W, y, SCAN_SLIDER_STEP, SCAN_TRACK_H, bg);
    gfx.fillRect(next, y, SCAN_SLIDER_STEP, SCAN_TRACK_H, TFT_CYAN);
  }
}

static void scanDrawButton(int b, bool pressed) {
  int16_t x = b * SCAN_BTN_STEP;
  bool muted = b == SCAN_BTN_MUTE && g_scanMutedShown;
  uint16_t bg = pressed ? (uint16_t)TFT_LIGHTGREY : muted ? (uint16_t)SCAN_OFF_RED : (uint16_t)SCAN_BTN_GREY;
  gfx.fillRoundRect(x, SCAN_BAR_Y + 4, SCAN_BTN_W, SCAN_BTN_H - 4, 10, bg);
  gfx.setFont(&fonts::FreeSansBold18pt7b);
  gfx.setTextSize(1);
  gfx.setTextPadding(0);
  gfx.setTextDatum(textdatum_t::middle_center);
  gfx.setTextColor(pressed ? (uint16_t)TFT_BLACK : (uint16_t)TFT_WHITE, bg);
  gfx.drawString(SCAN_BTN_TEXT[b], x + SCAN_BTN_W / 2, SCAN_BAR_Y + 2 + SCAN_BTN_H / 2);
}

static void scanDrawRadio(int i, const ScanRadio& r, bool soundOff, int16_t barNext) {
  ScanRadio& s = g_scanShown[i];
  int16_t y0 = i * SCAN_BLOCK_H;
  bool hold = r.state == SCAN_HOLD;
  uint16_t bg  = soundOff ? (uint16_t)SCAN_OFF_RED : (uint16_t)TFT_BLACK;
  uint16_t dim = soundOff ? (uint16_t)SCAN_OFF_GREY : (uint16_t)SCAN_DIM_GREY;
  bool recolour = g_scanRepaint || soundOff != g_scanSoundOffShown[i];
  bool all = recolour || s.state != r.state;

  gfx.setClipRect(0, y0, LCD_W, SCAN_BLOCK_H - 1);

  if (recolour) {
    g_scanSoundOffShown[i] = soundOff;
    gfx.fillRect(0, y0, LCD_W, SCAN_BLOCK_H - 1, bg);
  }

  if (s.state == SCAN_RUNNING && r.state != SCAN_RUNNING)
    gfx.fillRect(0, y0 + SCAN_TRACK_Y, LCD_W, SCAN_TRACK_H, bg);

  gfx.setFont(&fonts::FreeSansBold18pt7b);
  gfx.setTextSize(1);
  if (all || strcmp(s.freq, r.freq) != 0) {
    gfx.fillRect(0, y0 + SCAN_NAME_H, SCAN_FREQ_W, SCAN_TRACK_Y - SCAN_NAME_H, bg);
    gfx.setTextPadding(0);
    gfx.setTextDatum(textdatum_t::middle_left);
    gfx.setTextColor(!hold ? dim : soundOff ? (uint16_t)SCAN_OFF_FREQ : (uint16_t)TFT_RED, bg);
    gfx.drawString(r.freq, SCAN_MARGIN, y0 + SCAN_LINE_Y);
  }
  if (all || s.dbm != r.dbm) {
    char txt[12] = "";
    if (hold) snprintf(txt, sizeof(txt), "%d dBm", (int)r.dbm);
    gfx.setTextDatum(textdatum_t::middle_right);
    gfx.setTextColor(TFT_GREEN, bg);
    gfx.setTextPadding(SCAN_DBM_W);
    gfx.drawString(txt, LCD_W - SCAN_MARGIN, y0 + SCAN_LINE_Y);
    gfx.setTextPadding(0);
  }
  if (all || strcmp(s.name, r.name) != 0) {
    bool hangs = hold && strpbrk(r.name, "JQ") != nullptr;
    gfx.fillRect(0, y0, LCD_W, hold ? SCAN_NAME_H : SCAN_TRACK_Y, bg);
    gfx.setTextPadding(0);
    gfx.setTextDatum(textdatum_t::baseline_center);
    gfx.setTextColor(hold ? (uint16_t)TFT_WHITE : dim);
    float wide = 1, tall = 1;
    int capH = 0;
    for (const auto& f : SCAN_NAME_FONTS) {
      gfx.setFont(f.font);
      gfx.setTextSize(1);
      int tw = gfx.textWidth(r.name);
      wide = tw > 0 ? (float)(LCD_W - 2 * SCAN_MARGIN) / tw : SCAN_NAME_WIDEST;
      tall = hangs ? 1.4f : f.tall;
      capH = f.capH * tall;
      if (wide >= SCAN_NAME_NARROWEST) break;
    }
    gfx.setTextSize(wide < SCAN_NAME_WIDEST ? wide : SCAN_NAME_WIDEST, tall);
    gfx.drawString(r.name, LCD_W / 2, y0 + 1 + (hangs ? capH + 4 : (SCAN_NAME_H + capH) / 2));
    gfx.setTextSize(1);
  }
  if (r.state == SCAN_RUNNING) scanSlide(y0, g_scanSlider, barNext, all, bg);
  gfx.clearClipRect();
  s = r;
}

static void scanDrawUpdate() {
  ScanRadio cur[SCAN_RADIOS];
  portENTER_CRITICAL(&g_scanMux);
  memcpy(cur, g_scanIn, sizeof(cur));
  portEXIT_CRITICAL(&g_scanMux);

  if (millis() - g_scanRxMs > SCAN_STALE_MS) {
    if (g_scanAuto) g_scanToggle = true;
    for (int i = 0; i < SCAN_RADIOS; i++) {
      cur[i].state = SCAN_OFFLINE;
      snprintf(cur[i].name, sizeof(cur[i].name), "%s", g_stats.connected ? "CZEKAM NA DANE" : "BRAK SERWERA");
      cur[i].freq[0] = 0;
    }
  }
  int16_t barNext = scanSliderNext();
  uint8_t flags = g_scanFlags;
  for (int i = 0; i < SCAN_RADIOS; i++)
    scanDrawRadio(i, cur[i], (flags & (SCAN_FLAG_RADIO0_OFF << i)) != 0, barNext);
  g_scanSlider = barNext;

  bool muted = (flags & SCAN_FLAG_MUTED) != 0;
  if (muted != g_scanMutedShown) {
    g_scanMutedShown = muted;
    if (g_scanBtn != SCAN_BTN_MUTE) scanDrawButton(SCAN_BTN_MUTE, false);
  }
  g_scanRepaint = false;
}

static void scanPaintAll() {
  gfx.fillScreen(TFT_BLACK);
  gfx.fillRect(0, SCAN_BLOCK_H - 1, LCD_W, 1, SCAN_BTN_GREY);
  gfx.fillRect(0, 2 * SCAN_BLOCK_H - 1, LCD_W, 1, SCAN_BTN_GREY);
  g_scanMutedShown = (g_scanFlags & SCAN_FLAG_MUTED) != 0;
  for (int b = 0; b < SCAN_BTN_COUNT; b++) scanDrawButton(b, false);
  g_scanRepaint = true;
  scanDrawUpdate();
}

static void barPaintAll();

static void scanEnter() {
  g_scanMode = true;
  g_scanBtn = -1;
  g_scanBlockDown = false;
  g_scanRxMs = millis();
  linkSendOpt(OPT_SCANNER, 1);
  fbHome();   // the page is gfx's, in buffer 0 (g_scanMode keeps switching off meanwhile)
  if (g_fbLock) {
    xSemaphoreTake(g_fbLock, portMAX_DELAY);
    fbUntracked();
    xSemaphoreGive(g_fbLock);
  }
  scanPaintAll();
}

static void scanLeave() {
  g_scanMode = false;
  g_scanAuto = false;
  g_scanBtn = -1;
  g_scanBlockDown = false;
  gfx.setFont(&fonts::Font0);
  gfx.setTextPadding(0);
  gfx.setTextSize(1);
  gfx.fillScreen(TFT_BLACK);
  if (g_fbLock) {
    xSemaphoreTake(g_fbLock, portMAX_DELAY);
    fbUntracked();
    xSemaphoreGive(g_fbLock);
  }
  barPaintAll();
  // OPT_SCANNER 0 is also the server's cue to repaint everything.
  linkSendOpt(OPT_SCANNER, 0);
}

// ---------------------------------------------------------------- bottom bar (mirror mode)

#define BAR_Y      WS_H
#define BAR_SY     0          // where the bar is drawn (top)
#define BAR_H      (LCD_H - WS_H)
// The bar's colours follow the panel's light / dark mode (27.11, user: the mode for every screen,
// the moon switches it; OPT_DARK): dark grey with white icons, or light grey with dark ones.
#define BAR_BG_DARK    0x10A2
#define BAR_BTN_DARK   0x3A0C
#define BAR_BG_LIGHT   0xE73D     // (226, 229, 234)
#define BAR_BTN_LIGHT  0xBE7C     // (190, 205, 225)
#define BAR_FG_LIGHT   0x2966     // (40, 44, 52)
#define BAR_BG     ((uint16_t)(g_dark ? BAR_BG_DARK : BAR_BG_LIGHT))
#define BAR_BTN    ((uint16_t)(g_dark ? BAR_BTN_DARK : BAR_BTN_LIGHT))
#define BAR_FG     ((uint16_t)(g_dark ? (uint16_t)TFT_WHITE : (uint16_t)BAR_FG_LIGHT))
#define BAR_ZOOM   ((uint16_t)(g_dark ? 0xFFE0 : 0xCB20))   // the zoom %: yellow, dark orange on light

// The top bar (27.11): the screens as icons on the left - monitor, APRS, scanner, weather, power,
// camera, settings (BAR_LEFT_ORDER) - the link figures in the middle; on the right all sound
// off, the magnifier, dark mode (moon) and screen off.
#define BAR_ICON_W     40
#define BAR_LEFT_ICONS 5          // the screens 0-4: icon b = screen b
#define BAR_CAM        9          // the camera screen (5, 27.11): between power and settings
#define BAR_APRS       10         // the APRS screen (6, 13.12): between the monitor and the scanner
#define BAR_LEFT_SLOTS 7
#define BAR_ICONS      11         // 5 screens, 5 = magnifier, 6 = dark mode (moon), 7 = screen off, 8 = all sound off, 9 = camera, 10 = APRS
#define BAR_RIGHT_ICONS 4
static int8_t  g_barBtn = -1;

// The backlight out (the power icon, or no touch for the time set) also stops the server's pictures:
// it went on making them for a dark screen, most of the processor time it took (6.12). A touch lights
// the screen and the server repaints all of it. The message waits for room in the uplink instead of
// being dropped: a lost "go on" would leave the picture standing still.
static void screenOffSet(bool off) {
  g_screenOff = off;
  backlightSet(!off);
  if (!upQ) return;
  UpMsg m;
  m.len = 4;
  m.data[0] = MSG_OPT; m.data[1] = OPT_PAUSE; m.data[2] = off ? 1 : 0; m.data[3] = 0;
  xQueueSend(upQ, &m, pdMS_TO_TICKS(200));
}

// The left-hand icons, left to right (27.11: the camera between power and settings; 13.12, user: "najpierw
// mirror ekranu, potem aprs, potem skaner, reszta bez zmian").
static const int8_t BAR_LEFT_ORDER[BAR_LEFT_SLOTS] = { 0, BAR_APRS, 1, 2, 3, BAR_CAM, 4 };
static bool barIsScreen(int b) { return b < BAR_LEFT_ICONS || b == BAR_CAM || b == BAR_APRS; }
// The right-hand icons, left to right.
static const int8_t BAR_RIGHT_ORDER[BAR_RIGHT_ICONS] = { 8, 5, 6, 7 };

// The bar's colours through the picture's own curve (contrast, gamma, brightness - the server
// applies them to everything it sends; the bar is the panel's own drawing): every colour the bar
// uses goes through barCol, and a change repaints the bar (g_barRepaint).
static uint8_t g_lut5[32], g_lut6[64];
static void barLutBuild() {
  float c = constrain(g_set.contrast * 4, -255, 255);
  float factor = (259.0f * (c + 255.0f)) / (255.0f * (259.0f - c));
  float ex = 100.0f / constrain((int)g_set.gamma, 50, 300);
  float br = constrain((int)g_brightPct, 10, 100) / 100.0f;
  auto map8 = [&](int v8) {
    float v = factor * (v8 - 128.0f) + 128.0f;
    v = constrain(v, 0.0f, 255.0f) / 255.0f;
    return (int)lroundf(powf(v, ex) * br * 255.0f);
  };
  for (int i = 0; i < 32; i++) g_lut5[i] = (uint8_t)constrain(map8((i << 3) | (i >> 2)) >> 3, 0, 31);
  for (int i = 0; i < 64; i++) g_lut6[i] = (uint8_t)constrain(map8((i << 2) | (i >> 4)) >> 2, 0, 63);
}
static uint16_t barCol(uint16_t c) {
  return (uint16_t)((g_lut5[c >> 11] << 11) | (g_lut6[(c >> 5) & 63] << 5) | g_lut5[c & 31]);
}

static int16_t barButtonX(int b) {
  if (barIsScreen(b)) {
    int s = 0;
    while (s < BAR_LEFT_SLOTS - 1 && BAR_LEFT_ORDER[s] != b) s++;
    return s * BAR_ICON_W;
  }
  int p = 0;
  while (p < BAR_RIGHT_ICONS - 1 && BAR_RIGHT_ORDER[p] != b) p++;
  return LCD_W - (BAR_RIGHT_ICONS - p) * BAR_ICON_W;
}

static int barButtonAt(uint16_t x) {
  if (x < BAR_LEFT_SLOTS * BAR_ICON_W) return BAR_LEFT_ORDER[x / BAR_ICON_W];
  if (x >= LCD_W - BAR_RIGHT_ICONS * BAR_ICON_W) {
    int p = (x - (LCD_W - BAR_RIGHT_ICONS * BAR_ICON_W)) / BAR_ICON_W;
    return BAR_RIGHT_ORDER[p < BAR_RIGHT_ICONS ? p : BAR_RIGHT_ICONS - 1];
  }
  return -1;
}

// One icon, drawn with lines and fills in its 40 x 32 cell.
static void barDrawButton(int b, bool pressed) {
  int16_t x = barButtonX(b);
  bool active = (b < BAR_LEFT_ICONS && b == g_screen) || (b == BAR_CAM && g_screen == 5) || (b == BAR_APRS && g_screen == 6) ||
                (b == 5 && g_zoom100 > 100) || (b == 6 && g_dark);
  bool redMute = !pressed && b == 8 && g_muteAll;
  uint16_t bg = barCol(pressed ? (uint16_t)TFT_LIGHTGREY : redMute ? (uint16_t)0xC945
                       : active ? (uint16_t)BAR_BTN : (uint16_t)BAR_BG);
  uint16_t fg = barCol(pressed ? (uint16_t)TFT_BLACK : redMute ? (uint16_t)TFT_WHITE : BAR_FG);
  gfx.fillRect(x, BAR_SY, BAR_ICON_W, BAR_H, barCol(BAR_BG));
  gfx.fillRoundRect(x + 2, BAR_SY + 2, BAR_ICON_W - 4, BAR_H - 4, 5, bg);
  int16_t cx = x + BAR_ICON_W / 2, cy = BAR_SY + BAR_H / 2;
  // Portrait: the icon goes upright into a 28 x 28 sprite and onto the bar turned a quarter back.
  LovyanGFX* dv = &gfx;
  const bool turned = g_rot90 && g_iconSpr.getBuffer();
  if (turned) {
    dv = &g_iconSpr;
    g_iconSpr.fillScreen(bg);
    cx = 14; cy = 14;
  }
  switch (b) {
    case 0:   // monitor
      dv->drawRect(cx - 12, cy - 10, 24, 16, fg);
      dv->drawRect(cx - 11, cy - 9, 22, 14, fg);
      dv->fillRect(cx - 2, cy + 6, 4, 3, fg);
      dv->fillRect(cx - 7, cy + 9, 14, 2, fg);
      break;
    case 1: { // scanner: a spectrum line over a baseline
      const int8_t px[] = { -13, -8, -6, -4, -1, 2, 4, 6, 9, 13 };
      const int8_t py[] = { 7, 7, -7, 7, 7, 2, -2, 7, 7, 7 };
      for (int i = 0; i < 9; i++) {
        dv->drawLine(cx + px[i], cy + py[i], cx + px[i + 1], cy + py[i + 1], fg);
        dv->drawLine(cx + px[i], cy + py[i] - 1, cx + px[i + 1], cy + py[i + 1] - 1, fg);
      }
      dv->drawFastHLine(cx - 13, cy + 10, 26, fg);
      break;
    }
    case 2:   // weather: sun behind a cloud
      dv->drawCircle(cx - 5, cy - 4, 6, fg);
      for (int a = 0; a < 8; a++) {
        float r = a * 0.785398f;
        dv->drawLine(cx - 5 + (int)(8 * cosf(r)), cy - 4 + (int)(8 * sinf(r)),
                     cx - 5 + (int)(11 * cosf(r)), cy - 4 + (int)(11 * sinf(r)), fg);
      }
      dv->fillCircle(cx + 2, cy + 3, 6, fg);
      dv->fillCircle(cx + 9, cy + 5, 4, fg);
      dv->fillCircle(cx - 4, cy + 6, 4, fg);
      dv->fillRect(cx - 4, cy + 5, 13, 5, fg);
      break;
    case 3:   // power: a lightning bolt
      dv->fillTriangle(cx + 4, cy - 12, cx - 7, cy + 2, cx + 1, cy + 2, fg);
      dv->fillTriangle(cx - 4, cy + 12, cx + 7, cy - 2, cx - 1, cy - 2, fg);
      break;
    case 4:   // settings: a gear
      for (int a = 0; a < 8; a++) {
        float r = a * 0.785398f;
        dv->fillCircle(cx + (int)(9 * cosf(r)), cy + (int)(9 * sinf(r)), 3, fg);
      }
      dv->fillCircle(cx, cy, 8, fg);
      dv->fillCircle(cx, cy, 3, bg);
      break;
    case 5:   // magnifier
      dv->drawCircle(cx - 3, cy - 3, 7, fg);
      dv->drawCircle(cx - 3, cy - 3, 8, fg);
      for (int d = -1; d <= 1; d++) dv->drawLine(cx + 3 + d, cy + 3, cx + 10 + d, cy + 10, fg);
      break;
    case 6:   // dark mode: a moon
      dv->fillCircle(cx, cy, 10, fg);
      dv->fillCircle(cx + 6, cy - 4, 9, bg);
      break;
    case 7:   // screen off: the power sign
      for (int a = 0; a < 3; a++) dv->drawArc(cx, cy + 1, 10 - a, 9 - a, 300, 240 + 360, fg);
      dv->fillRect(cx - 1, cy - 11, 3, 11, fg);
      break;
    case BAR_APRS: // APRS (13.12, user: "jako logo zrób celownik GPSa, to kółko"): a ring, a dot, four ticks -
      // as tall and wide as the monitor's icon (user: "zmniejsz do wysokości i rozmiaru ikony komputera"): cy-10..cy+10
      dv->drawCircle(cx, cy, 6, fg);
      dv->drawCircle(cx, cy, 5, fg);
      dv->fillCircle(cx, cy, 2, fg);
      dv->fillRect(cx - 1, cy - 10, 3, 4, fg);
      dv->fillRect(cx - 1, cy + 7, 3, 4, fg);
      dv->fillRect(cx - 10, cy - 1, 4, 3, fg);
      dv->fillRect(cx + 7, cy - 1, 4, 3, fg);
      break;
    case BAR_CAM: // the camera: a camcorder
      dv->fillRoundRect(cx - 12, cy - 7, 17, 14, 3, fg);
      dv->fillTriangle(cx + 6, cy, cx + 12, cy - 6, cx + 12, cy + 6, fg);
      dv->fillCircle(cx - 4, cy, 3, bg);
      break;
    case 8: { // all sound off: a loudspeaker, crossed out while muted
      dv->fillRect(cx - 11, cy - 4, 6, 8, fg);
      dv->fillTriangle(cx - 6, cy - 4, cx + 1, cy - 11, cx + 1, cy + 11, fg);
      dv->fillTriangle(cx - 6, cy + 4, cx + 1, cy - 11, cx + 1, cy + 11, fg);
      if (g_muteAll) {
        for (int d = -1; d <= 1; d++) {
          dv->drawLine(cx + 4 + d, cy - 6, cx + 12 + d, cy + 6, fg);
          dv->drawLine(cx + 4 + d, cy + 6, cx + 12 + d, cy - 6, fg);
        }
      } else {
        dv->drawArc(cx + 1, cy, 6, 5, 300, 60, fg);
        dv->drawArc(cx + 1, cy, 11, 10, 300, 60, fg);
      }
      break;
    }
  }
  if (turned) g_iconSpr.pushRotateZoom(&gfx, x + BAR_ICON_W / 2, BAR_SY + BAR_H / 2, 270, 1, 1);
  barMirror(x, BAR_ICON_W);
}

static int screenIcon(uint8_t s) { return s < BAR_LEFT_ICONS ? s : s == 6 ? BAR_APRS : BAR_CAM; }

// The APRS screen's last picture (13.12, user: it came square by square for ~0.3 s where the weather screen was whole at
// once - "zastosuj zmianę 2"): kept when it is left, put back at once when it is shown again; the server's picture then
// changes only what changed meanwhile (its unchanged squares come again identical). PSRAM, WS_H rows of LCD_W.
static uint16_t* g_aprsSnap = nullptr;
static int       g_aprsSnapPhys = -1;   // g_mirrorPhys it was taken at (turned since: not used)
// Put back: what is still on the way from the screen before (its tiles, its film) is dropped until the new screen's
// whole picture comes (the server flags its datagrams DG_FLAG_REPAINT), at most 0.5 s.
static volatile bool     g_skipOld = false;
static volatile uint32_t g_skipFrom = 0;

// The last screen switches timed (13.12, user: "z ekranu aprs na inne ekrany coś trochę zacina"), /api/state "sw".
struct SwStat { uint8_t from, to; uint32_t saveUs, restoreUs, setUs, at, firstMs, drops0; };
static SwStat g_sw[8];
static volatile uint32_t g_swN = 0;

// The screen on show changes: the server is told (it draws the picture for it) and the icons follow.
static void screenSet(uint8_t s) {
  uint8_t old = g_screen;
  const size_t snapBytes = (size_t)WS_H * LCD_W * 2;
  const uint32_t swT0 = micros(), swMs0 = millis();   // the new screen's first datagram is timed from here
  uint32_t saveUs = 0, restoreUs = 0;
  // The screen before's waterfall messages still on the way are not drawn from now until the server's mark (g_wfWait).
  g_wfWaitFrom = millis();
  g_wfWait = g_screenMarks;
  const bool keepAprs = old == 6 && s != 6 && s_fbs[0];
  g_screen = s;
  g_wfWait = g_screenMarks;   // again: a mark for the screen before, landing just before the switch, cleared it
  // The scanner's waterfalls are no longer there: the next picture paints over them everywhere.
  wfForget();
  if (s == 6 && old != 6 && g_aprsSnap && g_aprsSnapPhys == g_mirrorPhys && !g_scanMode) {
    xSemaphoreTake(g_fbLock, portMAX_DELAY);
    const uint8_t sh = s_fbShown, as = s_fbAsked;
    const uint32_t t = micros();
    memcpy(s_fbs[sh] + (uint32_t)g_mirrorPhys * LCD_W, g_aprsSnap, snapBytes);
    if (as != sh) memcpy(s_fbs[as] + (uint32_t)g_mirrorPhys * LCD_W, g_aprsSnap, snapBytes);
    restoreUs = micros() - t;
    fbUntracked();   // the other buffers do not have it: brought up whole before they are shown
    xSemaphoreGive(g_fbLock);
    g_skipFrom = millis();
    g_skipOld = true;
  }
  linkSendOpt(OPT_SCREEN, s);
  barDrawButton(screenIcon(old), false);
  barDrawButton(screenIcon(s), false);
  barDrawButton(5, false);
  // The APRS screen's picture is kept only now, after the server was told (13.12, user: "z ekranu aprs na inne ekrany coś
  // trochę zacina"; measured: the copy takes 40-44 ms of PSRAM and held the whole switch that long - the bar and the
  // server's new picture came 42 ms later than from any other screen). The server draws the new screen meanwhile (20-130
  // ms), and none of it can reach the buffer on show before this is done: this is drawTask, which draws the datagrams; the
  // film decoders and the net task's waterfalls wait for g_fbLock (and the latter for the server's mark too).
  if (keepAprs) {
    if (!g_aprsSnap) g_aprsSnap = (uint16_t*)heap_caps_malloc(snapBytes, MALLOC_CAP_SPIRAM | MALLOC_CAP_8BIT);
    if (g_aprsSnap) {
      xSemaphoreTake(g_fbLock, portMAX_DELAY);
      const uint32_t t = micros();
      memcpy(g_aprsSnap, s_fbs[s_fbShown] + (uint32_t)g_mirrorPhys * LCD_W, snapBytes);
      saveUs = micros() - t;
      g_aprsSnapPhys = g_mirrorPhys;
      xSemaphoreGive(g_fbLock);
    }
  }
  SwStat w = { old, s, saveUs, restoreUs, micros() - swT0, swMs0, 0, 0 };
#if !WS_NO_UDP
  w.drops0 = g_rxDrops;
#endif
  g_sw[g_swN % 8] = w;
  g_swN = g_swN + 1;
}

#define BAR_STAT_GAP 24

// One stats field at a fixed place: the value right-aligned in a box as wide as `widest`, the
// unit right after the box. Only the digits change; nothing moves when a number gets longer or
// shorter (it used to: the whole line was one centred string). The background is painted only
// where the text is not, so the field does not flicker. Returns where the next field starts.
static int16_t barStatField(int16_t x, const char* value, const char* widest, const char* unit) {
  const int16_t yc = BAR_SY + BAR_H / 2;
  int16_t box = gfx.textWidth(widest), tw = gfx.textWidth(value);
  if (tw < box) gfx.fillRect(x, BAR_SY, box - tw, BAR_H, barCol(BAR_BG));
  gfx.setTextDatum(textdatum_t::middle_right);
  gfx.drawString(value, x + box, yc);
  int16_t ux = x + box + 4;
  gfx.setTextDatum(textdatum_t::middle_left);
  gfx.drawString(unit, ux, yc);
  return ux + gfx.textWidth(unit) + BAR_STAT_GAP;
}

// The middle of the bar: what is wrong with the link, the stats if asked for, or the zoom.
static void barDrawText() {
  if (g_scanMode) return;
  const int16_t x0 = BAR_LEFT_SLOTS * BAR_ICON_W + 4, w = LCD_W - x0 - BAR_RIGHT_ICONS * BAR_ICON_W - 4;
  if (g_rot90) {
    // Portrait: the bar is a narrow strip at the user's side, the figures do not fit.
    gfx.fillRect(x0, BAR_SY, w, BAR_H, barCol(BAR_BG));
    barMirror(x0, w);
    return;
  }
  // A different kind of content leaves nothing of the previous one behind.
  static uint8_t lastKind = 0xFF;
  uint8_t kind = !g_stats.connected ? 0 : g_set.stats ? 1 : 2;
  gfx.setFont(&fonts::Font2);
  gfx.setTextSize(1);
  gfx.setTextPadding(0);
  if (kind != lastKind) {
    gfx.fillRect(x0, BAR_SY, w, BAR_H, barCol(BAR_BG));
    lastKind = kind;
  }
  if (kind == 1) {
    // Fixed columns, white (dark in light mode), laid out once from the widest values so the block stays centred.
    gfx.setTextColor(barCol(BAR_FG), barCol(BAR_BG));
    static int16_t xStart = -1;
    if (xStart < 0) {
      int16_t total = gfx.textWidth("88.8") + 4 + gfx.textWidth("fps") + BAR_STAT_GAP
                    + gfx.textWidth("8888") + 4 + gfx.textWidth("kB/s") + BAR_STAT_GAP
                    + gfx.textWidth("-888") + 4 + gfx.textWidth("dBm") + BAR_STAT_GAP
                    + gfx.textWidth("255.255.255.255");
      xStart = x0 + (total < w ? (w - total) / 2 : 0);
    }
    char a[8], b[8], c[8];
    snprintf(a, sizeof(a), "%u.%u", g_stats.fps10 / 10, g_stats.fps10 % 10);
    snprintf(b, sizeof(b), "%u", g_stats.kbps);
    snprintf(c, sizeof(c), "%d", (int)g_stats.rssi);
    int16_t x = barStatField(xStart, a, "88.8", "fps");
    x = barStatField(x, b, "8888", "kB/s");
    x = barStatField(x, c, "-888", "dBm");
    // The address, left-aligned at its fixed place; the rest of its field cleared. While the
    // picture is zoomed (two fingers, the magnifier) the zoom in % stands there instead, yellow.
    char zt[20];
    const char* last = g_ipStr;
    if (g_zoom100 > 100) {
      snprintf(zt, sizeof(zt), "zoom %u%%", (unsigned)g_zoom100);
      last = zt;
      gfx.setTextColor(barCol(BAR_ZOOM), barCol(BAR_BG));
    }
    gfx.setTextDatum(textdatum_t::middle_left);
    gfx.drawString(last, x, BAR_SY + BAR_H / 2);
    int16_t end = x + gfx.textWidth(last), lim = x0 + w - 4;
    if (end < lim) gfx.fillRect(end, BAR_SY, lim - end, BAR_H, barCol(BAR_BG));
    barMirror(x0, w);
    return;
  }
  char t[96];
  uint16_t fg = TFT_GREEN;
  if (kind == 0) {
    snprintf(t, sizeof(t), "%s", WiFi.status() == WL_CONNECTED ? "szukam serwera..." : "brak WiFi");
    fg = 0xFD20;
  } else if (g_zoom100 > 100) {
    snprintf(t, sizeof(t), "zoom %u%%", (unsigned)g_zoom100);
    fg = BAR_ZOOM;
  } else {
    t[0] = 0;
  }
  gfx.setFont(&fonts::Font2);
  gfx.setTextSize(1);
  gfx.setTextDatum(textdatum_t::middle_center);
  gfx.setTextColor(barCol(fg), barCol(BAR_BG));
  gfx.setTextPadding(w - 8);
  gfx.drawString(t, x0 + w / 2, BAR_SY + BAR_H / 2);
  gfx.setTextPadding(0);
  barMirror(x0, w);
}

static void barPaintAll() {
  if (g_scanMode) return;
  gfx.fillRect(0, BAR_SY, LCD_W, BAR_H, barCol(BAR_BG));
  for (int b = 0; b < BAR_ICONS; b++) barDrawButton(b, g_barBtn == b);
  barDrawText();
  barMirror(0, LCD_W);
  g_barDirty = false;
}

// ---------------------------------------------------------------- touch
//
// GT911 contacts become, depending on where and how they land:
//  * the bottom bar or the scanner page: this panel's own buttons (UI events for drawTask);
//  * one finger on the mirror: a touch in Windows (MSG_TOUCHES) - after WS_TOUCH_HOLD_MS or as
//    soon as it moves, so the first finger of a pinch never clicks;
//  * two fingers on the mirror: zoom and pan of the mirrored picture (MSG_VIEW), or, with the
//    "two fingers to Windows" setting, every finger goes to Windows as it is.
//
// A finger the settings page puts down (POST /api/touch) runs through the same path, so the
// whole chain can be tested without a hand on the glass.

static portMUX_TYPE g_simMux = portMUX_INITIALIZER_UNLOCKED;
static uint32_t g_simStart = 0, g_simMs = 0;
static uint16_t g_simX0 = 0, g_simY0 = 0, g_simX1 = 0, g_simY1 = 0;

static void postUi(uint8_t kind, bool scan, uint16_t x, uint16_t y) {
  UiEvt e = { kind, (uint8_t)scan, x, y };
  xQueueSend(uiQ, &e, 0);
}

// Every contact in mask that is down, as one MSG_TOUCHES; y is kept on the canvas.
static void sendTouches(uint8_t flags, const Contact* c, uint8_t mask) {
  if (!touchLinkUp()) return;
  uint8_t m[3 + TOUCH_MAX * 5];
  size_t i = 0;
  m[i++] = MSG_TOUCHES;
  m[i++] = flags;
  size_t np = i++;
  uint8_t n = 0;
  for (int k = 0; k < TOUCH_MAX; k++) {
    if (!(mask & (1 << k)) || !c[k].on) continue;
    int yy = (int)c[k].y - MIRROR_Y;
    uint16_t x = c[k].x, y = yy < 0 ? 0 : (yy >= WS_H ? WS_H - 1 : yy);
    m[i++] = (uint8_t)k;
    m[i++] = x & 0xFF; m[i++] = x >> 8;
    m[i++] = y & 0xFF; m[i++] = y >> 8;
    n++;
  }
  m[np] = n;
  txRaw(m, i);
  g_touchesSent = g_touchesSent + 1;
}

static void twoFingers(const Contact* c, uint16_t& cx, uint16_t& cy, uint16_t& dist) {
  int a = -1, b = -1;
  for (int k = 0; k < TOUCH_MAX && b < 0; k++) {
    if (!c[k].on) continue;
    if (a < 0) a = k; else b = k;
  }
  if (b < 0) { cx = cy = dist = 0; return; }
  int dx = (int)c[a].x - c[b].x, dy = (int)c[a].y - c[b].y;
  cx = (c[a].x + c[b].x) / 2;
  int cyy = (c[a].y + c[b].y) / 2 - MIRROR_Y;
  cy = cyy < 0 ? 0 : (cyy >= WS_H ? WS_H - 1 : cyy);
  dist = (uint16_t)sqrtf((float)(dx * dx + dy * dy));
}

static void touchTask(void*) {
  Contact slot[TOUCH_MAX] = {};
  TouchPoint pts[TOUCH_MAX + 1];
  enum : uint8_t { T_IDLE, T_PENDING, T_WIN, T_VIEW, T_UI, T_TAP, T_DEAD } st = T_IDLE;
  int8_t   first = -1;
  bool     firstScan = false;     // T_UI: whether it began on the scanner page
  uint16_t p0x = 0, p0y = 0, lastX = 0, lastY = 0;
  uint32_t t0 = 0, lastSend = 0, tapUpAt = 0, lastView = 0;
  uint32_t releaseAt[2] = { 0, 0 };
  uint8_t  winMask = 0;
  uint16_t sentX[TOUCH_MAX] = {}, sentY[TOUCH_MAX] = {};
  uint16_t vX = 0, vY = 0, vD = 0;
  bool     simWasOn = false;
  const uint8_t SIM_TID = 0xFF;

  auto downMask = [&]() {
    uint8_t m = 0;
    for (int k = 0; k < TOUCH_MAX; k++) if (slot[k].on) m |= 1 << k;
    return m;
  };
  auto release = [&](uint32_t now) {
    sendTouches(0, slot, 0);
    releaseAt[0] = now + 60;
    releaseAt[1] = now + 200;
    winMask = 0;
  };
  auto sendWin = [&](uint32_t now) {
    sendTouches(0, slot, winMask);
    lastSend = now;
    for (int k = 0; k < TOUCH_MAX; k++) { sentX[k] = slot[k].x; sentY[k] = slot[k].y; }
  };

  for (;;) {
    vTaskDelay(pdMS_TO_TICKS(WS_TOUCH_POLL_MS));
    uint32_t now = millis();

    int n = (g_touchOk && !(g_dbg & 2)) ? touchRead(pts, TOUCH_MAX) : -1;

    // The simulated finger.
    bool simOn = false;
    uint16_t simX = 0, simY = 0;
    portENTER_CRITICAL(&g_simMux);
    if (g_simMs) {
      uint32_t e = now - g_simStart;
      if (e < g_simMs) {
        simOn = true;
        simX = g_simX0 + (int32_t)(g_simX1 - g_simX0) * (int32_t)e / (int32_t)g_simMs;
        simY = g_simY0 + (int32_t)(g_simY1 - g_simY0) * (int32_t)e / (int32_t)g_simMs;
      } else {
        g_simMs = 0;
      }
    }
    portEXIT_CRITICAL(&g_simMux);
    if (n < 0 && (simOn || simWasOn)) {
      // No news from the glass, but the simulated finger moved: the real ones stay as they are.
      n = 0;
      for (int k = 0; k < TOUCH_MAX; k++)
        if (slot[k].on && slot[k].tid != SIM_TID) pts[n++] = { slot[k].tid, slot[k].x, slot[k].y };
    }
    if (n >= 0 && simOn && n < TOUCH_MAX) pts[n++] = { SIM_TID, simX, simY };
    simWasOn = simOn;

    if (n >= 0) {
      bool seen[TOUCH_MAX] = {};
      for (int i = 0; i < n; i++) {
        int k = -1;
        for (int j = 0; j < TOUCH_MAX; j++) if (slot[j].on && slot[j].tid == pts[i].tid) { k = j; break; }
        if (k < 0) {
          for (int j = 0; j < TOUCH_MAX; j++) if (!slot[j].on && !seen[j]) { k = j; break; }
          if (k < 0) continue;
          slot[k].on = true;
          slot[k].tid = pts[i].tid;
        }
        slot[k].x = pts[i].x;
        slot[k].y = pts[i].y;
        seen[k] = true;
      }
      for (int k = 0; k < TOUCH_MAX; k++) if (slot[k].on && !seen[k]) slot[k].on = false;
    }

    uint8_t down = downMask();
    int count = __builtin_popcount(down);
    bool scan = g_scanMode;

    if (count) g_lastTouchMs = now;
    else if (g_autoOffMin && !g_screenOff && !g_scanMode && now - g_lastTouchMs > (uint32_t)g_autoOffMin * 60000UL) {
      // Nobody touched it for the time set on the settings screen: the backlight goes out.
      screenOffSet(true);
    }
    if (g_screenOff && count && st == T_IDLE) {
      screenOffSet(false);
      st = T_DEAD;
    }

    switch (st) {
      case T_IDLE: {
        if (!count) break;
        first = __builtin_ctz(down);
        p0x = lastX = slot[first].x;
        p0y = lastY = slot[first].y;
        t0 = now;
        g_touchX = p0x; g_touchY = p0y;
        releaseAt[0] = releaseAt[1] = 0;
        if (scan || p0y < MIRROR_Y) {
          st = T_UI;
          firstScan = scan;
          postUi(UI_DOWN, scan, p0x, p0y);
        } else if (!touchLinkUp()) {
          st = T_DEAD;              // nobody to send it to
        } else if (g_set.twoFinger) {
          st = T_WIN;
          winMask = down;
          sendWin(now);
        } else if (count >= 2) {
          st = T_VIEW;
          twoFingers(slot, vX, vY, vD);
          sendView(VIEW_BEGIN, vX, vY, vD);
          lastView = now;
        } else {
          st = T_PENDING;
        }
        break;
      }

      case T_PENDING: {
        if (scan || !touchLinkUp()) { st = count ? T_DEAD : T_IDLE; break; }
        if (!slot[first].on) {
          // A quick tap: down where it landed, and the lift a moment later, so that Windows
          // sees a press and not a contact of no duration.
          Contact tap[TOUCH_MAX] = {};
          tap[first] = { true, 0, p0x, p0y };
          sendTouches(0, tap, 1 << first);
          tapUpAt = now + 40;
          st = T_TAP;
        } else if (count >= 2) {
          st = T_VIEW;
          twoFingers(slot, vX, vY, vD);
          sendView(VIEW_BEGIN, vX, vY, vD);
          lastView = now;
        } else if (now - t0 >= WS_TOUCH_HOLD_MS ||
                   abs((int)slot[first].x - p0x) > WS_TOUCH_SLOP_PX ||
                   abs((int)slot[first].y - p0y) > WS_TOUCH_SLOP_PX) {
          // It is a touch, from where it landed.
          Contact start[TOUCH_MAX] = {};
          start[first] = { true, 0, p0x, p0y };
          sendTouches(0, start, 1 << first);
          st = T_WIN;
          winMask = 1 << first;
          sendWin(now);
        }
        break;
      }

      case T_TAP:
        if (now >= tapUpAt) {
          release(now);
          st = count ? T_DEAD : T_IDLE;
        }
        break;

      case T_WIN: {
        if (scan || !touchLinkUp()) {
          sendTouches(TOUCHES_CANCEL, slot, 0);
          winMask = 0;
          st = count ? T_DEAD : T_IDLE;
          break;
        }
        if (!g_set.twoFinger && count >= 2) {
          // A second finger turns it into a zoom: the touch so far is cancelled, not clicked.
          sendTouches(TOUCHES_CANCEL, slot, 0);
          winMask = 0;
          st = T_VIEW;
          twoFingers(slot, vX, vY, vD);
          sendView(VIEW_BEGIN, vX, vY, vD);
          lastView = now;
          break;
        }
        uint8_t was = winMask;
        winMask = g_set.twoFinger ? down : (winMask & down);
        if (!winMask) {
          release(now);
          st = count ? T_DEAD : T_IDLE;
          break;
        }
        bool moved = winMask != was;
        for (int k = 0; k < TOUCH_MAX && !moved; k++)
          if ((winMask & (1 << k)) && (slot[k].x != sentX[k] || slot[k].y != sentY[k])) moved = true;
        if (moved || now - lastSend >= 50) sendWin(now);
        break;
      }

      case T_VIEW: {
        if (scan || !touchLinkUp() || count < 2) {
          sendView(VIEW_END, vX, vY, vD);
          st = count ? T_DEAD : T_IDLE;
          break;
        }
        uint16_t x, y, d;
        twoFingers(slot, x, y, d);
        if ((abs((int)x - vX) >= 2 || abs((int)y - vY) >= 2 || abs((int)d - vD) >= 2) && now - lastView >= 30) {
          vX = x; vY = y; vD = d;
          sendView(VIEW_UPDATE, vX, vY, vD);
          lastView = now;
        }
        break;
      }

      case T_UI:
        if (!slot[first].on) {
          postUi(UI_UP, firstScan, lastX, lastY);
          st = count ? T_DEAD : T_IDLE;
        } else {
          lastX = slot[first].x;
          lastY = slot[first].y;
        }
        break;

      case T_DEAD:
        if (!count) st = T_IDLE;
        break;
    }

    // The empty set again, in case the first one was dropped on the way.
    for (int r = 0; r < 2; r++) {
      if (releaseAt[r] && (int32_t)(now - releaseAt[r]) >= 0) {
        releaseAt[r] = 0;
        if (st == T_IDLE) sendTouches(0, slot, 0);
      }
    }
    g_touchBusy = st == T_PENDING || st == T_WIN || st == T_VIEW || st == T_TAP;
  }
}

// ---------------------------------------------------------------- draw task

static void showServerTextIfFirst() {
  if (!g_showServerText) return;
  g_showServerText = false;
  if (g_stats.framesDrawn != 0) return;
  splash("Polaczono", g_serverTextL1, g_serverTextL2[0] ? g_serverTextL2 : nullptr, 1);
}

// Decodes one rectangle (tw tiles x one tile row) into g_stage. False when it cannot be.
static bool decodeRect(uint8_t mode, const uint8_t* src, uint16_t len, uint16_t w) {
  static uint8_t jpgBuf[JPEG_HDR_RESERVE + DG_MAX_BYTES + 2];
  uint32_t px = (uint32_t)w * TILE_H;
  if (mode == ENC_JPEG) {
    if (len == 0 || len > DG_MAX_BYTES) return false;
    memcpy(jpgBuf + JPEG_HDR_RESERVE, src, len);
    int off = jpegAssemble(jpgBuf, w, TILE_H, len);
    if (off < 0) return false;
    bool ok = false;
    uint32_t t0 = micros();
    bool opened = jpegDec.openRAM(jpgBuf + off, JPEG_HDR_RESERVE - off + len + 2, jpegNoDraw);
    g_perfOpenUs = g_perfOpenUs + (micros() - t0);
    if (opened) {
      jpegDec.setPixelType(RGB565_BIG_ENDIAN);
      jpegDec.setFramebuffer(g_stage);
      ok = jpegDec.decode(0, 0, 0) != 0;
      jpegDec.close();
    }
    g_perfJpegUs = g_perfJpegUs + (micros() - t0);
    g_perfJpegN  = g_perfJpegN + 1;
    g_perfJpegPx = g_perfJpegPx + px;
    return ok;
  }
  if (mode == ENC_RAW) {
    if (len != px * 2) return false;
    memcpy(g_stage, src, len);
    return true;
  }
  if (mode <= ENC_PAL4) {
    decodeStrip(mode, src, len, (uint8_t*)g_stage, px);
    return true;
  }
  return false;
}

#if !WS_NO_UDP
// drawTask only. Draws the rectangles of one datagram; true when it closes a frame. A
// rectangle over tiles a newer datagram already drew is not drawn over them (see the CYD).
// A DATA or FILM datagram's picture was drawn for another screen than the one on show (13.12, user: "zawias to połowa
// ekranu w skanerze a połowa w aprs. po przejściu z jednego ekranu na ekran aprs"): the server marks each with its
// screen (DG_FLAG_SCREEN) and what is still on the way from the screen just left is dropped - the new screen's whole
// picture follows it. Measured cause: the scanner's picture went out flagged as the APRS screen's whole picture and was
// painted over the APRS screen's kept picture (screenSet). Unmarked (an older server): drawn as before.
static inline bool dgOtherScreen(uint8_t flags) {
  return (flags & DG_FLAG_SCREEN) && ((flags >> DG_SCREEN_SHIFT) & 7) != g_screen;
}

static bool drawDatagram(const uint8_t* d, uint16_t n, uint32_t seq) {
  uint8_t  rects = d[8];
  uint16_t p = DG_HDR_BYTES;
  for (uint8_t r = 0; r < rects; r++) {
    if (p + DG_RECT_HDR_BYTES > n) break;
    uint8_t  tx = d[p], ty = d[p + 1], tw = d[p + 2], mode = d[p + 3];
    uint16_t len = rdU16(d + p + 4);
    p += DG_RECT_HDR_BYTES;
    if (tw == 0 || tw > DG_MAX_RECT_TILES || tx + tw > TILES_X || ty >= TILES_Y || p + len > n) break;
    const uint8_t* src = d + p;
    p += len;

    uint16_t t0 = ty * TILES_X + tx;
    uint32_t fresh = 0;
    for (uint8_t i = 0; i < tw; i++)
      if ((int32_t)(seq - tileSeq[t0 + i]) > 0 && !wfTile(tx + i, ty)) fresh |= 1u << i;
    if (!fresh) { g_rxStale = g_rxStale + 1; continue; }

    uint16_t w = tw * TILE_W;
    if (!decodeRect(mode, src, len, w)) continue;

    // Checked again under the lock: a film decoder on the other core may have drawn newer
    // tiles here while this rectangle was being decoded.
    xSemaphoreTake(g_fbLock, portMAX_DELAY);
    // The screen changed while this datagram was being drawn (screenSet puts the APRS picture back under this lock).
    if (dgOtherScreen(d[1])) { xSemaphoreGive(g_fbLock); break; }
    fresh = 0;
    for (uint8_t i = 0; i < tw; i++)
      if ((int32_t)(seq - tileSeq[t0 + i]) > 0 && !wfTile(tx + i, ty)) fresh |= 1u << i;
    uint16_t x0 = tx * TILE_W, y0 = ty * TILE_H;
    if (fresh == (tw == 32 ? 0xFFFFFFFFu : ((1u << tw) - 1))) {
      fbBlit(x0, y0, w, TILE_H, g_stage, w);
    } else {
      for (uint8_t a = 0; a < tw;) {
        if (!((fresh >> a) & 1)) { a++; continue; }
        uint8_t b = a;
        while (b < tw && ((fresh >> b) & 1)) b++;
        fbBlit(x0 + a * TILE_W, y0, (b - a) * TILE_W, TILE_H, g_stage + a * TILE_W, w);
        a = b;
      }
    }
    for (uint8_t i = 0; i < tw; i++)
      if ((fresh >> i) & 1) { tileSeq[t0 + i] = seq; tverMark(t0 + i, seq); }
    xSemaphoreGive(g_fbLock);
  }
  return (d[1] & DG_FLAG_FRAME_END) != 0;
}

// ---------------------------------------------------------------- film bands (DG_FILM)
//
// The server sends the film rectangle every frame as bands of up to 400x64 px, each a
// standalone JPEG scan in a few datagrams. udpRxTask collects the fragments straight into one
// of the band's two PSRAM buffers (filmCollect); a complete band goes to filmTask on core 0
// (even bands) or core 1 (odd bands), which decodes it with esp_new_jpeg 16 lines at a time and
// blits each block under g_fbLock with drawDatagram's tileSeq rule. Measured 26.11: a 400x64
// band in 6 ms, a 400x448 frame on both cores at ~7.9 Mpx/s (the per-datagram JPEG strips
// managed ~1 Mpx/s on one core). A lost fragment loses its band for one frame, never resent.

#define FILM_SLOTS     3   // one collecting, one queued, one decoding
#define FILM_BUF_BYTES (JPEG_HDR_RESERVE + FILM_SCAN_MAX + 2)

static FilmBuf       g_film[FILM_MAX_BANDS][FILM_SLOTS];
static QueueHandle_t filmQ[2];
static volatile uint32_t g_filmDone[2] = {0, 0}, g_filmUs[2] = {0, 0};
static volatile uint32_t g_filmDropped = 0, g_filmBusy = 0, g_filmStale = 0, g_filmErr = 0, g_filmSkipped = 0;
static TaskHandle_t  g_filmTask[2] = { nullptr, nullptr };
static volatile bool g_filmBlkInternal[2] = { false, false };

// Frame sync (27.11). A complete band used to go to a decoder at once, and under load each band
// dropped frames of its own: bands of two or three frames showed side by side, a torn picture at
// every fast scene change. Now the complete bands are held (state 3) and handed to both decoders
// together, once all bands the server listed for the newest frame (frameBands) are in - or, if
// one was lost, FILM_HOLD_MS after it started. With page flipping (flipOn) they go into a buffer
// not on show (g_asmBuf) and filmPresentTask puts it on show when the last band is decoded; one
// frame is assembled at a time, and while one is, the held bands wait - a newer copy of a band
// replaces the older one, so what waits is always the newest picture. udpRxTask only.
#define FILM_HOLD_MS 60

static QueueHandle_t presentQ = nullptr;
static portMUX_TYPE  g_fpMux = portMUX_INITIALIZER_UNLOCKED;
static volatile uint32_t g_filmPresented = 0, g_filmDirect = 0;

// A decoder finished (or skipped) a band: the last one of a frame hands its buffer to the presenter.
static void filmBandDone(const FilmJob& j, bool ok) {
  (void)ok;
  if (j.back == FILM_DIRECT) return;
  portENTER_CRITICAL(&g_fpMux);
  uint8_t left = g_asmPending > 0 ? --g_asmPending : 0;
  portEXIT_CRITICAL(&g_fpMux);
  if (left == 0) {
    uint8_t bk = j.back;
    if (!presentQ || xQueueSend(presentQ, &bk, 0) != pdTRUE) g_asmBuf = -1;
  }
}
static uint16_t g_ffFrame = 0, g_ffMask = 0, g_ffDone = 0;
static bool     g_ffAny = false;
static uint32_t g_ffStartMs = 0;
static FilmJob  g_ffHeld[FILM_MAX_BANDS];
static uint8_t  g_ffHeldN = 0;
static volatile uint32_t g_filmWhole = 0, g_filmPart = 0;   // frames released complete / incomplete

// Hands the held bands to the decoders. False when they have to wait: page flipping on and the
// previous frame not on show yet.
static bool filmRelease(bool whole) {
  if (!g_ffHeldN) return true;
  uint8_t bk = FILM_DIRECT;
  if (flipOn() && presentQ) {
    if (g_asmBuf >= 0) return false;
    uint8_t s = s_fbShown, a = s_fbAsked, k = 0;
    while (k == s || k == a) k++;
    bk = k;
    memset(g_twrit, 0, sizeof(g_twrit));
    g_asmPending = g_ffHeldN;
    g_asmBuf = (int8_t)k;
  } else {
    g_filmDirect = g_filmDirect + 1;
  }
  if (whole) g_filmWhole = g_filmWhole + 1; else g_filmPart = g_filmPart + 1;
  // Alternately to the two decoders, starting with the one that has less waiting.
  int q = uxQueueMessagesWaiting(filmQ[1]) <= uxQueueMessagesWaiting(filmQ[0]) ? 1 : 0;
  uint8_t n = g_ffHeldN;
  g_ffHeldN = 0;
  for (uint8_t i = 0; i < n; i++) {
    FilmJob j = g_ffHeld[i];
    j.back = bk;
    j.idx = i;
    FilmBuf& f = g_film[j.band][j.slot];
    f.state = 2;
    if (xQueueSend(filmQ[q], &j, 0) != pdTRUE) {
      f.state = 0;
      g_filmBusy = g_filmBusy + 1;
      filmBandDone(j, false);
    }
    q ^= 1;
  }
  return true;
}

// A complete band joins the held ones (in place of an older copy of the same band).
static void filmHold(const FilmJob& j, FilmBuf* f) {
  f->state = 3;
  bool placed = false;
  for (uint8_t i = 0; i < g_ffHeldN; i++) {
    if (g_ffHeld[i].band != j.band) continue;
    g_film[j.band][g_ffHeld[i].slot].state = 0;   // filmCollect only completes newer copies
    g_filmSkipped = g_filmSkipped + 1;
    g_ffHeld[i] = j;
    placed = true;
    break;
  }
  if (!placed && g_ffHeldN < FILM_MAX_BANDS) g_ffHeld[g_ffHeldN++] = j;
  if (f->frame == g_ffFrame) g_ffDone |= (uint16_t)(1u << j.band);
  if ((g_ffDone & g_ffMask) == g_ffMask) filmRelease(true);
}

// A new UDP session (the server restarted, the panel reconnected): its film frames count from
// the start again, and a band slot left collecting or held from the last session made every
// new frame look older than what that band had - 27.11: one band stuck on an old picture.
static void filmSessionReset() {
  g_ffAny = false;
  for (uint8_t i = 0; i < g_ffHeldN; i++) g_film[g_ffHeld[i].band][g_ffHeld[i].slot].state = 0;
  g_ffHeldN = 0;
  for (int b = 0; b < FILM_MAX_BANDS; b++)
    for (int k = 0; k < FILM_SLOTS; k++)
      if (g_film[b][k].state == 1 || g_film[b][k].state == 3) g_film[b][k].state = 0;
}

// udpRxTask, every pass: held bands whose frame is complete (waiting for a buffer) or whose
// missing band never came.
static void filmHoldTick(uint32_t now) {
  if (!g_ffHeldN) return;
  bool whole = (g_ffDone & g_ffMask) == g_ffMask;
  if (whole || now - g_ffStartMs >= FILM_HOLD_MS) filmRelease(whole);
}

// udpRxTask only. Always true - the fragment arrived, so it is acknowledged even when the
// decoders are behind and it has to be dropped: counted as lost, it made the server cut its
// rate for everything (27.11). The decoders then just show the newest frame they get to.
static bool filmCollect(const uint8_t* rx, int n, uint32_t seq) {
  if (!g_filmReady || n <= FILM_HDR_BYTES) return true;
  if (dgOtherScreen(rx[1])) return true;                         // the screen before's film, on the way still (13.12)
  if (g_skipOld && millis() - g_skipFrom < 500) return true;   // the screen before's film, on the way still
  uint16_t frame = rdU16(rx + 8);
  uint8_t  band = rx[10], frag = rx[11], frags = rx[12];
  uint8_t  tx = rx[13], ty = rx[14], tw = rx[15], th = rx[16];
  uint16_t scanLen = rdU16(rx + 17);
  uint16_t frameBands = rdU16(rx + 19);
  uint8_t  half = (rx[1] & DG_FLAG_FILM_HALF) ? 1 : 0;
  uint32_t part = (uint32_t)(n - FILM_HDR_BYTES);
  if (band >= FILM_MAX_BANDS || frags == 0 || frags > FILM_MAX_FRAGS || frag >= frags ||
      tw == 0 || tw > (half ? 2 * FILM_MAX_W_TILES : FILM_MAX_W_TILES) || th == 0 || th > FILM_BAND_H_TILES ||
      (half && ((tw & 1) || (th & 1))) ||
      tx + tw > TILES_X || ty + th > TILES_Y || scanLen == 0 || scanLen > FILM_SCAN_MAX ||
      (uint32_t)frag * FILM_FRAG_BYTES + part > scanLen) {
    g_filmErr = g_filmErr + 1;
    return true;
  }
  if (!g_ffAny || (int16_t)(frame - g_ffFrame) > 0) {
    // A newer frame starts: whatever of the last one is complete goes now (the rest was lost) -
    // or, while the previous frame is still on its way to the screen, waits with the new one.
    filmRelease(false);
    g_ffAny = true;
    g_ffFrame = frame;
    g_ffMask = frameBands;
    g_ffDone = 0;
    g_ffStartMs = millis();
  }
  FilmBuf* b = g_film[band];
  FilmBuf* f = nullptr;
  for (int s = 0; s < FILM_SLOTS; s++)
    if (b[s].state == 1 && b[s].frame == frame) { f = &b[s]; break; }
  if (!f) {
    // Older than what this band already has (or this very frame, complete already): useless.
    for (int s = 0; s < FILM_SLOTS; s++) {
      if (b[s].state == 0) continue;
      int16_t d = (int16_t)(b[s].frame - frame);
      if (d > 0 || (d == 0 && b[s].state != 1)) return true;
    }
    // A newer frame: an older one still collecting would only be stale once complete.
    for (int s = 0; s < FILM_SLOTS; s++)
      if (b[s].state == 1) { b[s].state = 0; g_filmDropped = g_filmDropped + 1; }
    for (int s = 0; s < FILM_SLOTS; s++)
      if (b[s].state == 0) { f = &b[s]; break; }
    if (!f) { g_filmBusy = g_filmBusy + 1; return true; }
    f->frame = frame; f->frags = frags; f->got = 0; f->mask = 0; f->scanLen = scanLen;
    f->tx = tx; f->ty = ty; f->tw = tw; f->th = th; f->seq = seq; f->half = half; f->flags = rx[1];
    f->state = 1;
  }
  if (f->frags != frags || f->scanLen != scanLen || f->half != half) { g_filmErr = g_filmErr + 1; return true; }
  if (f->mask & (1u << frag)) return true;
  memcpy(f->mem + JPEG_HDR_RESERVE + (uint32_t)frag * FILM_FRAG_BYTES, rx + FILM_HDR_BYTES, part);
  f->mask |= 1u << frag;
  if ((int32_t)(seq - f->seq) < 0) f->seq = seq;
  if (++f->got == frags) {
    // Held until the newest frame is whole (see filmRelease); a late band of an older frame
    // joins the held ones too and goes with them (tileSeq keeps it from painting over newer).
    FilmJob j = { band, (uint8_t)(f - b), FILM_DIRECT, 0 };
    filmHold(j, f);
  }
  return true;
}

// One decoded 16-line block of a band, tile by tile, only where nothing newer has been drawn
// (the same rule as drawDatagram, under the same lock): into buffer bk, the frame's own (page
// flipping), or onto the screen (FILM_DIRECT).
static void filmPut(uint8_t bk, int x, int y, int w, int h, const uint16_t* src, int stride) {
  if (bk == FILM_DIRECT) fbBlit(x, y, w, h, src, stride);
  else fbBlitTo(s_fbs[bk], x, y, w, h, src, stride);
}
static inline void filmMark(uint8_t bk, uint16_t t, uint32_t seq) {
  tileSeq[t] = seq;
  if (bk == FILM_DIRECT) { tverMark(t, seq); return; }
  g_tver[bk][t] = seq;
  g_twrit[t] = 1;
}

static void filmBlitRow(uint8_t bk, uint8_t tx, uint8_t ty, uint8_t tw, uint32_t seq, const uint16_t* src, uint16_t w,
                        uint8_t flags) {
  uint16_t t0 = ty * TILES_X + tx;
  uint16_t x0 = tx * TILE_W, y0 = ty * TILE_H;
  xSemaphoreTake(g_fbLock, portMAX_DELAY);
  if (dgOtherScreen(flags)) { xSemaphoreGive(g_fbLock); return; }   // the screen changed meanwhile (13.12)
  uint64_t fresh = 0;
  for (uint8_t i = 0; i < tw; i++)
    if ((int32_t)(seq - tileSeq[t0 + i]) > 0) fresh |= 1ull << i;
  for (uint8_t a = 0; a < tw;) {
    if (!((fresh >> a) & 1)) { a++; continue; }
    uint8_t e = a;
    while (e < tw && ((fresh >> e) & 1)) e++;
    filmPut(bk, x0 + a * TILE_W, y0, (e - a) * TILE_W, TILE_H, src + a * TILE_W, w);
    a = e;
  }
  for (uint8_t i = 0; i < tw; i++)
    if ((fresh >> i) & 1) filmMark(bk, t0 + i, seq);
  xSemaphoreGive(g_fbLock);
  if (!fresh) g_filmStale = g_filmStale + 1;
}

// A decoded block of a half-size scan (16 rows of sw px) onto two tile rows, each pixel doubled
// both ways, only where nothing newer has been drawn (the rule of filmBlitRow).
static void filmBlitRowX2(uint8_t bk, uint8_t tx, uint8_t ty, uint8_t tw, uint32_t seq, const uint16_t* src, uint16_t sw,
                          uint8_t flags) {
  static uint16_t line[LCD_W];   // filled and used under g_fbLock only
  uint16_t t0 = ty * TILES_X + tx;
  uint16_t x0 = tx * TILE_W, y0 = ty * TILE_H;
  xSemaphoreTake(g_fbLock, portMAX_DELAY);
  if (dgOtherScreen(flags)) { xSemaphoreGive(g_fbLock); return; }   // the screen changed meanwhile (13.12)
  uint64_t fresh = 0;
  for (uint8_t i = 0; i < tw; i++)
    if ((int32_t)(seq - tileSeq[t0 + i]) > 0) fresh |= 1ull << i;
  for (uint8_t r = 0; r < TILE_H; r++) {
    const uint16_t* s = src + (size_t)(r >> 1) * sw;
    for (uint16_t x = 0; x < (uint16_t)tw * TILE_W / 2; x++) { line[2 * x] = s[x]; line[2 * x + 1] = s[x]; }
    for (uint8_t a = 0; a < tw;) {
      if (!((fresh >> a) & 1)) { a++; continue; }
      uint8_t e = a;
      while (e < tw && ((fresh >> e) & 1)) e++;
      filmPut(bk, x0 + a * TILE_W, y0 + r, (e - a) * TILE_W, 1, line + a * TILE_W, 0);
      a = e;
    }
  }
  for (uint8_t i = 0; i < tw; i++)
    if ((fresh >> i) & 1) filmMark(bk, t0 + i, seq);
  xSemaphoreGive(g_fbLock);
  if (!fresh) g_filmStale = g_filmStale + 1;
}

static bool filmDecode(FilmBuf& f, uint8_t* blk, uint8_t bk) {
  uint16_t w = f.tw * TILE_W, h = f.th * TILE_H;
  if (f.half) { w /= 2; h /= 2; }
  uint16_t tablesLen = g_filmTablesLen;
  int off = jpegAssembleWith(f.mem, w, h, f.scanLen, g_filmTables, tablesLen);
  if (off < 0) { g_filmErr = g_filmErr + 1; return false; }
  bool ok = false;
  jpeg_dec_config_t cfg = DEFAULT_JPEG_DEC_CONFIG();
  cfg.output_type  = JPEG_PIXEL_FORMAT_RGB565_BE;
  cfg.block_enable = true;
  jpeg_dec_handle_t dec = nullptr;
  if (jpeg_dec_open(&cfg, &dec) != JPEG_ERR_OK) { g_filmErr = g_filmErr + 1; return false; }
  jpeg_dec_io_t io = {};
  io.inbuf     = f.mem + off;
  io.inbuf_len = JPEG_HDR_RESERVE - off + f.scanLen + 2;
  jpeg_dec_header_info_t info = {};
  int cnt = 0;
  if (jpeg_dec_parse_header(dec, &io, &info) == JPEG_ERR_OK && info.width == w && info.height == h &&
      jpeg_dec_get_process_count(dec, &cnt) == JPEG_ERR_OK) {
    io.outbuf = blk;
    ok = true;
    for (int k = 0; k < cnt && k < (f.half ? f.th / 2 : f.th); k++) {
      if (jpeg_dec_process(dec, &io) != JPEG_ERR_OK) { g_filmErr = g_filmErr + 1; ok = false; break; }
      if (g_scanMode) { ok = false; break; }   // the scanner page covers the picture now
      if (f.half) {
        // 16 rows of the half-size scan = two tile rows on the screen.
        for (int j = 0; j < 2 && 2 * k + j < f.th; j++)
          filmBlitRowX2(bk, f.tx, f.ty + 2 * k + j, f.tw, f.seq, (const uint16_t*)blk + (size_t)j * 8 * w, w, f.flags);
      } else {
        filmBlitRow(bk, f.tx, f.ty + k, f.tw, f.seq, (const uint16_t*)blk, w, f.flags);
      }
    }
  } else {
    g_filmErr = g_filmErr + 1;
  }
  jpeg_dec_close(dec);
  return ok;
}

static void filmTask(void* arg) {
  const int core = (int)(intptr_t)arg;
  const size_t blkBytes = (size_t)FILM_MAX_W_TILES * TILE_W * TILE_H * 2;
  // Internal RAM decodes ~20% faster than PSRAM, but only while WiFi keeps enough of it:
  // film running, the internal heap bottoms out near 30 KB (27.11), so only core 1's decoder
  // (the one WiFi does not share) gets an internal block; core 0's stays in PSRAM.
  uint8_t* blk = nullptr;
  if (core == 1 && heap_caps_get_free_size(MALLOC_CAP_INTERNAL) > blkBytes + 20000)
    blk = (uint8_t*)heap_caps_aligned_alloc(16, blkBytes, MALLOC_CAP_INTERNAL | MALLOC_CAP_8BIT);
  bool internal = blk != nullptr;
  g_filmBlkInternal[core] = internal;
  if (!blk) blk = (uint8_t*)heap_caps_aligned_alloc(16, blkBytes, MALLOC_CAP_SPIRAM | MALLOC_CAP_8BIT);
  Serial.printf("[film] dekoder na rdzeniu %d, bufor bloku %s\n", core, internal ? "RAM" : "PSRAM");
  for (;;) {
    FilmJob j;
    if (xQueueReceive(filmQ[core], &j, portMAX_DELAY) != pdTRUE) continue;
    FilmBuf& f = g_film[j.band][j.slot];
    // A newer frame of this band already complete (queued or on the other core): this one
    // could only be painted over at once - skip it (27.11: ~1 in 8 decodes went to waste).
    bool newer = false;
    for (int s = 0; s < FILM_SLOTS; s++) {
      const FilmBuf& o = g_film[j.band][s];
      if (s != j.slot && o.state == 2 && (int16_t)(o.frame - f.frame) > 0) { newer = true; break; }
    }
    if (newer) {
      g_filmSkipped = g_filmSkipped + 1;
      f.state = 0;
      filmBandDone(j, false);
      continue;
    }
    uint32_t t0 = micros();
    bool ok = blk && !g_scanMode && filmDecode(f, blk, j.back);
    g_filmUs[core] = g_filmUs[core] + (micros() - t0);
    g_filmDone[core] = g_filmDone[core] + 1;
    f.state = 0;
    filmBandDone(j, ok);
  }
}

// Puts a film frame, decoded whole into its own buffer, on show: once the switch asked for before
// has happened (until then the buffer on show is not settled), the buffer takes from the one on
// show every tile it is behind on (fbCatchUp) and the panel is told to read it from the next
// refresh on. Dropped (never shown) when switching went off meanwhile - the scanner page, another
// screen, fbHome.
static void filmPresentTask(void*) {
  for (;;) {
    uint8_t k;
    if (xQueueReceive(presentQ, &k, portMAX_DELAY) != pdTRUE) continue;
    uint32_t t0 = millis();
    while (s_fbShown != s_fbAsked && millis() - t0 < 120) xSemaphoreTake(g_flipSem, pdMS_TO_TICKS(30));
    xSemaphoreTake(g_fbLock, portMAX_DELAY);
    if (flipOn() && s_fbShown == s_fbAsked && k != s_fbShown) {
      fbCatchUp(s_fbShown, k);
      lcdShow(k);
      g_flips = g_flips + 1;
      g_filmPresented = g_filmPresented + 1;
    } else {
      g_flipDrops = g_flipDrops + 1;
    }
    g_asmBuf = -1;
    xSemaphoreGive(g_fbLock);
  }
}
#endif

// A touch on the panel's own controls: the bottom bar, or anything on the scanner page.
static void handleUi(const UiEvt& e) {
  if (e.kind == UI_DOWN) {
    if (e.scan) {
      if (!g_scanMode) return;
      if (e.y >= SCAN_BAR_Y - 10) {
        int b = e.x / SCAN_BTN_STEP;
        if (b >= SCAN_BTN_COUNT) b = SCAN_BTN_COUNT - 1;
        g_scanBtn = b;
        scanDrawButton(b, true);
      } else {
        g_scanBlockDown = true;
        g_scanDownX = e.x;
        g_scanDownY = e.y;
      }
    } else if (!g_scanMode) {
      int b = barButtonAt(e.x);
      if (b >= 0) { g_barBtn = b; barDrawButton(b, true); }
    }
    return;
  }

  // UI_UP
  if (e.scan) {
    if (g_scanBtn >= 0) {
      int b = g_scanBtn;
      g_scanBtn = -1;
      if (!g_scanMode) return;
      scanDrawButton(b, false);
      int at = e.x / SCAN_BTN_STEP;
      if (at >= SCAN_BTN_COUNT) at = SCAN_BTN_COUNT - 1;
      if (at != b || e.y < SCAN_BAR_Y - 30) return;   // slid off the button: no press
      if (b == SCAN_BTN_SCREEN) scanLeave();
      else sendScanCmd(SCAN_BTN_CMD[b]);
    } else if (g_scanBlockDown) {
      g_scanBlockDown = false;
      // A tap on a radio's block turns that radio's sound on or off - at once, as there is no
      // double tap to wait for here.
      if (g_scanMode && abs((int)e.x - g_scanDownX) <= 30 && abs((int)e.y - g_scanDownY) <= 30 &&
          e.y < SCAN_BAR_Y) {
        int radio = e.y / SCAN_BLOCK_H;
        if (radio < SCAN_RADIOS) sendScanCmd(SCAN_CMD_SOUND + radio);
      }
    }
    return;
  }
  if (g_barBtn >= 0) {
    int b = g_barBtn;
    g_barBtn = -1;
    if (g_scanMode) return;
    barDrawButton(b, false);
    if (barButtonAt(e.x) != b || e.y > BAR_SY + BAR_H + 20) return;
    if (barIsScreen(b)) {
      // 1 is the server's scanner screen (waterfall, the top bar stays); the panel's own full-screen
      // scanner page now only opens by itself on a transmission (scanPop), if that is on.
      screenSet(b == BAR_CAM ? 5 : b == BAR_APRS ? 6 : (uint8_t)b);
    } else if (b == 5) {
      if (g_screen == 0) sendView(VIEW_RESET, 0, 0, 0);   // LUPA on / off
      else if (g_screen == 1) {
        // The scanner screen (2.12): the server swaps the cards for the 2 m waterfall over the whole
        // screen, and back. The old waterfall rectangles are forgotten here so the new layout's
        // tiles are not kept out of them for the next 3 s.
        wfForget();
        sendView(VIEW_RESET, 0, 0, 0);
      } else {
        // The panel's other screens (13.12, user: "lupa niech działa na wszystkich ekranach panelu"): the server
        // magnifies its own picture twice, a finger moves the view; its own waterfalls are not drawn here meanwhile.
        wfForget();
        sendView(VIEW_RESET, 0, 0, 0);
      }
    } else if (b == 6) {
      linkSendOpt(OPT_DARK, 1);                            // dark mode on / off (the server confirms)
    } else if (b == 8) {
      linkSendOpt(OPT_MUTEALL, 1);                         // all sound on / off (the server confirms)
    } else {
      screenOffSet(true);
    }
  }
}

static void drawTask(void*) {
  bool     inFrame   = false;
  uint32_t frameT0   = 0;
  uint32_t lastBytes = 0, lastRate = 0, lastScan = 0, lastBar = 0;
  uint32_t framesThisWindow = 0;
  bool     otaShown = false;

  // The end of a frame, whichever transport delivered it: count it and (over TCP) acknowledge
  // it. Nothing has to be flushed - the panel already shows whatever is in the frame buffer.
  auto closeFrame = [&](uint32_t ackSeq, bool tcpAck) {
    inFrame = false;
    uint32_t now    = millis();
    uint16_t blitMs = (uint16_t)(now - frameT0);
    framesThisWindow++;
    g_stats.framesDrawn = g_stats.framesDrawn + 1;
    if (g_stats.framesDrawn == 1 && !g_scanMode) barPaintAll();   // the splash covered the bar
    g_stats.blitMs = blitMs;
    g_stats.rssi   = WiFi.RSSI();
    if (now - lastRate >= 1000) {
      uint32_t elapsed = now - lastRate;
      g_stats.fps10 = (uint16_t)((framesThisWindow * 10000UL + elapsed / 2) / elapsed);
      g_stats.kbps = (uint16_t)((g_stats.bytesIn - lastBytes) / 1024);
      framesThisWindow = 0;
      lastBytes = g_stats.bytesIn;
      lastRate  = now;
      if (g_set.stats) g_barDirty = true;
    }
    if (tcpAck) sendAck(ackSeq, blitMs, g_stats.fps10);
  };
  auto beginJob = [&]() {
    if (!inFrame) { inFrame = true; frameT0 = millis(); }
  };

  for (;;) {
    UiEvt ev;
    while (xQueueReceive(uiQ, &ev, 0) == pdTRUE) handleUi(ev);

    // The panel turned upside down or back (OPT_ROTATE): buffer 0 on show, every buffer black,
    // the bar drawn turned at its new place, and the whole picture asked for again (what came
    // before this was drawn the old way round).
    if (g_rotWant != g_rotNow && !g_scanMode) {
      fbHome();
      xSemaphoreTake(g_fbLock, portMAX_DELAY);
      g_rotNow = g_rotWant;
      g_rot180 = g_rotNow == 1;
      g_rot90 = g_rotNow == 2;
      g_mirrorPhys = g_rot180 ? 0 : MIRROR_Y;
      g_barPhys = g_rot180 ? WS_H : 0;
      for (int k = 0; k < s_nfbs; k++) memset(s_fbs[k], 0, (size_t)LCD_W * LCD_H * 2);
      wfForget();
      if (g_tver[0]) {
        for (int k = 0; k < 3; k++) {
          memset(g_tver[k], 0, sizeof(uint32_t) * TILES_X * TILES_Y);
          g_tverOk[k] = k == s_fbAsked;
        }
        memset(g_twrit, 0, sizeof(g_twrit));
      }
      xSemaphoreGive(g_fbLock);
      gfx.setRotation(g_rot180 ? 2 : 0);
      barPaintAll();
      linkRequestFullRefresh();
    }

    // Brightness, contrast or gamma changed: the bar in the new colours.
    if (g_barRepaint && !g_scanMode) {
      g_barRepaint = false;
      barLutBuild();
      barPaintAll();
    }
    // The bar's text asked for (the zoom while two fingers pinch, ...): at once, up to 10 times a
    // second, also while pictures keep coming (the idle branch below waits for a quiet moment).
    {
      static uint32_t lastText = 0;
      uint32_t now = millis();
      if (g_barDirty && !g_scanMode && now - lastText >= 100 && (g_stats.framesDrawn != 0 || !g_stats.connected)) {
        lastText = now;
        g_barDirty = false;
        barDrawText();
      }
    }
    // Settings changed from the server, kept once the slider has stopped moving.
    if (g_setDirtyMs && millis() - g_setDirtyMs > 3000) {
      g_setDirtyMs = 0;
      settingsSave();
      lcdResync();
    }

    if (g_scanToggle) {
      // An opening the transmission asked for waits until no finger is on the mirror: it would
      // otherwise yank the picture away mid-drag (and cancel the touch in Windows).
      bool hold = !g_scanMode && g_scanAuto && g_touchBusy;
      if (!hold) {
        portENTER_CRITICAL(&g_scanMux);
        g_scanToggle = false;
        bool open = !g_scanMode;
        portEXIT_CRITICAL(&g_scanMux);
        g_barBtn = -1;
        if (open) scanEnter(); else scanLeave();
      }
    }

    StripJob job;
    if (xQueueReceive(drawQ, &job, pdMS_TO_TICKS(20)) != pdTRUE) {
#if !WS_NO_UDP
      // Over UDP a frame's last datagram may be lost, and nothing else would end the frame.
      // It is not counted: only a frame the panel saw the end of is one.
      if (inFrame && g_udpSession != 0) inFrame = false;
#endif
      uint32_t now = millis();
      if (g_scanMode) {
        if (now - lastScan >= SCAN_FRAME_MS) { lastScan = now; scanDrawUpdate(); }
      } else {
        showServerTextIfFirst();
        if (g_barBtnDirty) {
          g_barBtnDirty = false;
          barDrawButton(5, g_barBtn == 5);
        }
        if (g_barDarkDirty) {
          g_barDarkDirty = false;
          barDrawButton(6, g_barBtn == 6);
        }
        if (g_barMuteDirty) {
          g_barMuteDirty = false;
          barDrawButton(8, g_barBtn == 8);
        }
        if (!(g_dbg & 8) && (g_barDirty || now - lastBar >= 1000)) {
          lastBar = now;
          if (g_stats.framesDrawn != 0 || !g_stats.connected) {
            g_barDirty = false;
            barDrawText();
          }
        }
      }
      if (g_otaActive && !otaShown) {
        otaShown = true;
        splash("Aktualizacja", "wgrywanie nowego firmware...", "obraz moze migac", 1);
      }
      if (g_restartPending) {
        splash("Zapisano", g_restartMsg, "Restart...", 1);
        delay(600);
        ESP.restart();
      }
      continue;
    }

    if (g_scanMode) {
      if (job.kind == JOB_FRAME_END) closeFrame(job.seq, true);
#if !WS_NO_UDP
      else if (job.kind == JOB_DGRAM) xQueueSend(dgFreeQ, &job.slot, 0);
      else if (job.kind == JOB_UFRAME_END) { /* nothing held */ }
#endif
      else xQueueSend(freeQ, &job.slot, 0);
      continue;
    }

    if (!inFrame) showServerTextIfFirst();

    if (job.kind == JOB_STRIP) {
      beginJob();
      xSemaphoreTake(g_fbLock, portMAX_DELAY);
      fbBlit(job.x, job.y, job.w, job.h, (const uint16_t*)pool[job.slot], job.w);
      fbUntracked();
      xSemaphoreGive(g_fbLock);
      xQueueSend(freeQ, &job.slot, 0);
      continue;
    }

    if (job.kind == JOB_JPEG) {
      beginJob();
      uint32_t t0 = micros();
      bool opened = jpegDec.openRAM(pool[job.slot] + job.off, job.len, jpegNoDraw);
      g_perfOpenUs = g_perfOpenUs + (micros() - t0);
      if (opened) {
        jpegDec.setPixelType(RGB565_BIG_ENDIAN);
        jpegDec.setFramebuffer(g_stage);
        bool ok = jpegDec.decode(0, 0, 0) != 0;
        jpegDec.close();
        g_perfJpegUs = g_perfJpegUs + (micros() - t0);
        g_perfJpegN  = g_perfJpegN + 1;
        g_perfJpegPx = g_perfJpegPx + (uint32_t)job.w * job.h;
        if (ok) {
          xSemaphoreTake(g_fbLock, portMAX_DELAY);
          fbBlit(job.x, job.y, job.w, job.h, g_stage, job.w);
          fbUntracked();
          xSemaphoreGive(g_fbLock);
        }
      }
      xQueueSend(freeQ, &job.slot, 0);
      continue;
    }

#if !WS_NO_UDP
    if (job.kind == JOB_DGRAM) {
      const uint8_t* d = dgRing + (size_t)job.slot * DG_MAX_BYTES;
      if (dgOtherScreen(d[1])) {
        // Drawn for the screen just left (13.12): its whole picture with the repaint flag too - it no longer ends
        // g_skipOld below, only the new screen's does.
        g_rxOtherScreen = g_rxOtherScreen + 1;
        xQueueSend(dgFreeQ, &job.slot, 0);
        continue;
      }
      if (g_skipOld) {
        // The APRS screen's kept picture is on show: the screen before's tiles still on the way are dropped until the
        // new screen's whole picture starts (13.12).
        if ((d[1] & DG_FLAG_REPAINT) || millis() - g_skipFrom >= 500) g_skipOld = false;
        else { xQueueSend(dgFreeQ, &job.slot, 0); continue; }
      }
      if (g_swN) {   // the new screen's first datagram drawn (/api/state "sw")
        SwStat& w = g_sw[(g_swN - 1) % 8];
        if (!w.firstMs) w.firstMs = millis() - w.at + 1;
      }
      if (job.x == g_udpSession) {
        if (g_tileSeqReset) {
          g_tileSeqReset = false;
          xSemaphoreTake(g_fbLock, portMAX_DELAY);
          memset(tileSeq, 0, sizeof(tileSeq));
          // The seqs start again: the tile versions mean nothing now; the buffer on show is the
          // picture, the others take all of it at their next switch.
          if (g_tver[0]) {
            for (int k = 0; k < 3; k++) memset(g_tver[k], 0, sizeof(uint32_t) * TILES_X * TILES_Y);
            memset(g_twrit, 0, sizeof(g_twrit));
            for (int k = 0; k < 3; k++) g_tverOk[k] = k == s_fbAsked;   // on show, or about to be
          }
          xSemaphoreGive(g_fbLock);
        }
        beginJob();
        bool frameEnd = drawDatagram(d, job.len, job.seq);
        xQueueSend(dgFreeQ, &job.slot, 0);
        if (frameEnd) closeFrame(job.seq, false);
      } else {
        xQueueSend(dgFreeQ, &job.slot, 0);
      }
      continue;
    }
#endif

#if !WS_NO_UDP
    if (job.kind == JOB_UFRAME_END) {
      if (job.x == g_udpSession) { beginJob(); closeFrame(job.seq, false); }
      continue;
    }
#endif

    closeFrame(job.seq, true);   // JOB_FRAME_END
  }
}

// ---------------------------------------------------------------- splash / provisioning

// Three lines in the middle of the mirror's area; the bottom bar stays. l2Size 2 draws the
// second line large (the IP address shown while waiting for the server).
static void splash(const char* l1, const char* l2, const char* l3, uint8_t l2Size) {
  fbHome();   // gfx draws into buffer 0
  if (g_fbLock) {
    xSemaphoreTake(g_fbLock, portMAX_DELAY);
    fbUntracked();
    xSemaphoreGive(g_fbLock);
  }
  gfx.fillRect(0, MIRROR_Y, LCD_W, WS_H, TFT_BLACK);
  gfx.setTextSize(1);
  gfx.setTextPadding(0);
  gfx.setTextDatum(textdatum_t::middle_center);
  gfx.setTextColor(TFT_WHITE, TFT_BLACK);
  gfx.setFont(&fonts::FreeSansBold24pt7b);
  gfx.drawString(l1, LCD_W / 2, MIRROR_Y + 170);
  if (l2) {
    gfx.setFont(l2Size >= 2 ? &fonts::FreeSansBold24pt7b : &fonts::FreeSans18pt7b);
    gfx.drawString(l2, LCD_W / 2, MIRROR_Y + 250);
  }
  if (l3) {
    gfx.setFont(&fonts::FreeSans12pt7b);
    gfx.setTextColor(TFT_LIGHTGREY, TFT_BLACK);
    gfx.drawString(l3, LCD_W / 2, MIRROR_Y + 310);
  }
}

static WebServer portal(80);
static DNSServer dnsServer;

static const char PORTAL_HTML[] PROGMEM =
  "<!doctype html><meta charset=utf-8>"
  "<meta name=viewport content='width=device-width,initial-scale=1'>"
  "<title>Waveshare Monitor</title>"
  "<style>body{font:16px system-ui;margin:0;padding:24px;background:#111;color:#eee}"
  "h1{font-size:20px}label{display:block;margin:14px 0 4px}"
  "input{width:100%;padding:10px;border-radius:8px;border:1px solid #444;"
  "background:#1c1c1c;color:#eee;box-sizing:border-box}"
  "button{margin-top:20px;width:100%;padding:12px;border:0;border-radius:8px;"
  "background:#f5c518;font-weight:600}p{color:#999;font-size:13px}</style>"
  "<h1>Waveshare Monitor &mdash; konfiguracja</h1><form method=POST action=/save>"
  "<label>Sie&#263; WiFi (SSID)</label><input name=ssid required>"
  "<label>Has&#322;o</label><input name=pass type=password>"
  "<label>IP serwera <span style=color:#777>(puste = szukaj automatycznie)</span></label>"
  "<input name=host placeholder=192.168.1.10>"
  "<button type=submit>Zapisz i uruchom ponownie</button></form>"
  "<p>Po zapisaniu monitor po&#322;&#261;czy si&#281; z sieci&#261; "
  "i sam znajdzie serwer w LAN.</p>";

static void runProvisioning() {
  WiFi.mode(WIFI_AP);
  WiFi.softAP("WS-Monitor-Setup");
  delay(300);
  splash("Konfiguracja", "WiFi: WS-Monitor-Setup", "http://192.168.4.1", 1);

  dnsServer.start(53, "*", WiFi.softAPIP());
  portal.onNotFound([]() { portal.send_P(200, "text/html", PORTAL_HTML); });
  portal.on("/", []() { portal.send_P(200, "text/html", PORTAL_HTML); });
  portal.on("/save", HTTP_POST, []() {
    settingsSaveWifi(portal.arg("ssid").c_str(), portal.arg("pass").c_str(),
                     portal.arg("host").c_str());
    portal.send(200, "text/html",
                "<meta charset=utf-8><body style='font:16px system-ui;"
                "background:#111;color:#eee;padding:24px'>Zapisano. Restart...");
    delay(400);
    ESP.restart();
  });
  portal.begin();

  for (;;) {
    dnsServer.processNextRequest();
    portal.handleClient();
    delay(2);
  }
}

// ---------------------------------------------------------------- settings web server

static volatile uint8_t g_cpuLoad[2] = {0, 0};

// Load of each core from how much of the last second its idle task ran. Read straight from the
// two idle tasks' run-time counters - NOT with uxTaskGetSystemState(), as the CYD firmware did:
// that walks every task (stack high-water marks included) inside a critical section, and the
// millisecond or two with interrupts off on core 1 made the LCD's bounce-buffer interrupt late,
// which showed as the picture jumping every few seconds (measured: 22 jumps in 70 s with it,
// none without).
static void sampleCpuLoad() {
  static uint32_t lastMs = 0;
  static uint64_t lastUs = 0;
  static uint64_t lastIdle[2] = {0, 0};
  uint32_t now = millis();
  if (now - lastMs < 1000) return;
  lastMs = now;

  uint64_t us = esp_timer_get_time();
  for (int c = 0; c < 2; c++) {
    uint64_t idle = ulTaskGetIdleRunTimeCounterForCore(c);
    if (lastUs != 0 && us > lastUs) {
      int load = 100 - (int)(100ULL * (idle - lastIdle[c]) / (us - lastUs));
      g_cpuLoad[c] = (uint8_t)constrain(load, 0, 100);
    }
    lastIdle[c] = idle;
  }
  lastUs = us;
}

static String settingsStateJson() {
#if !WS_NO_UDP
  char udp[400];
  // film: [decoded on core 0, core 1, decode us core 0, core 1, bands given up incomplete,
  //        fragments refused (decoders behind), blocks not drawn (newer there), errors,
  //        free stack of the two decoder tasks in bytes]
  snprintf(udp, sizeof(udp),
    ",\"udp\":%s,\"udpReady\":%s,\"rxDgrams\":%lu,\"rxDrops\":%lu,\"rxStale\":%lu,\"rxOtherScreen\":%lu,\"wfWaitMaxMs\":%lu,\"maxRxGapMs\":%lu,"
    "\"filmReady\":%s,\"film\":[%lu,%lu,%lu,%lu,%lu,%lu,%lu,%lu,%u,%u,%lu,%d,%d,%lu,%lu,%lu,%lu]",
    g_udpSession != 0 ? "true" : "false", g_udpReady ? "true" : "false",
    (unsigned long)g_rxDgrams, (unsigned long)g_rxDrops, (unsigned long)g_rxStale,
    (unsigned long)g_rxOtherScreen, (unsigned long)g_wfWaitMaxMs, (unsigned long)g_rxMaxGapMs,
    g_filmReady ? "true" : "false",
    (unsigned long)g_filmDone[0], (unsigned long)g_filmDone[1],
    (unsigned long)g_filmUs[0], (unsigned long)g_filmUs[1],
    (unsigned long)g_filmDropped, (unsigned long)g_filmBusy, (unsigned long)g_filmStale,
    (unsigned long)g_filmErr,
    g_filmTask[0] ? (unsigned)uxTaskGetStackHighWaterMark(g_filmTask[0]) : 0u,
    g_filmTask[1] ? (unsigned)uxTaskGetStackHighWaterMark(g_filmTask[1]) : 0u,
    (unsigned long)g_filmSkipped, g_filmBlkInternal[0] ? 1 : 0, g_filmBlkInternal[1] ? 1 : 0,
    (unsigned long)g_filmWhole, (unsigned long)g_filmPart, (unsigned long)g_filmPresented, (unsigned long)g_filmDirect);
#else
  const char* udp = "";
#endif
  // The scan-out's events (see LcdStats in board.h): the last 16 as [ms since boot, "J"|"V", us].
  char lcd[700];
  int lp = snprintf(lcd, sizeof(lcd),
                    ",\"lcdFrames\":%lu,\"lcdJumps\":%lu,\"lcdVlates\":%lu,\"lcdMaxJumpUs\":%lu,\"lcdMaxVlateUs\":%lu,\"nowMs\":%lu,\"lcdLast\":[",
                    (unsigned long)s_lcd.frames, (unsigned long)s_lcd.jumps, (unsigned long)s_lcd.vlates,
                    (unsigned long)s_lcd.maxJumpUs, (unsigned long)s_lcd.maxVlateUs,
                    (unsigned long)(esp_timer_get_time() / 1000));
  uint32_t total = s_lcd.jumps + s_lcd.vlates;
  uint32_t nh = total < 16 ? total : 16;
  for (uint32_t k = 0; k < nh && lp < (int)sizeof(lcd) - 40; k++) {
    uint8_t i = (s_lcd.head + 16 - nh + k) & 15;
    lp += snprintf(lcd + lp, sizeof(lcd) - lp, "%s[%lu,\"%c\",%ld]", k ? "," : "",
                   (unsigned long)s_lcd.atMs[i], s_lcd.kind[i], (long)s_lcd.val[i]);
  }
  snprintf(lcd + lp, sizeof(lcd) - lp, "]");
  // Page flipping: buffers in use, the one on show, switches made / frames dropped, tiles caught up.
  char fbs[260];
  // The panel's own waterfall rows (13.12): rows, the longest gap since the last read (ms), gaps over 90 ms, rows drawn
  // by page flip, the longest and the summed time a row took here (us). The maxima start again with every read.
  snprintf(fbs, sizeof(fbs), ",\"fbs\":%u,\"fbShown\":%u,\"flips\":%lu,\"flipDrops\":%lu,\"flipTiles\":%lu"
           ",\"wf\":[%lu,%lu,%lu,%lu,%lu,%lu]",
           (unsigned)(g_tver[0] ? s_nfbs : 1), (unsigned)s_fbShown, (unsigned long)g_flips,
           (unsigned long)g_flipDrops, (unsigned long)g_flipTiles,
           (unsigned long)g_wfRows, (unsigned long)g_wfGapMax, (unsigned long)g_wfGapsLate, (unsigned long)g_wfFlipRows,
           (unsigned long)g_wfDrawMax, (unsigned long)g_wfDrawSum);
  g_wfGapMax = 0;
  g_wfDrawMax = 0;
  // Why the panel last started, and the self-healing of a link without the server (30.11.2026).
  const char* why;
  switch (esp_reset_reason()) {
    case ESP_RST_POWERON:  why = "zasilanie"; break;
    case ESP_RST_EXT:      why = "przycisk RESET"; break;
    case ESP_RST_SW:       why = "programowo (zapis ustawien)"; break;
    case ESP_RST_PANIC:    why = "blad programu (panic)"; break;
    case ESP_RST_INT_WDT:  why = "watchdog przerwan"; break;
    case ESP_RST_TASK_WDT: why = "watchdog zadan"; break;
    case ESP_RST_WDT:      why = "watchdog (tak tez po aktualizacji przez WiFi)"; break;
    case ESP_RST_BROWNOUT: why = "spadek napiecia"; break;
    case ESP_RST_DEEPSLEEP: why = g_gentle ? "lagodny start po spadku napiecia" : "wybudzenie"; break;
    default:               why = "inny"; break;
  }
  if (g_prevSelfRestartMs) why = "sam: brak serwera";
  uint32_t nss = g_noServerSince;
  // The last screen switches (13.12): [from, to, APRS picture kept us, put back us, the whole switch us, the new screen's
  // first datagram drawn ms after it (0 none yet), datagrams dropped (slots full) until the next switch].
  static char swj[520];   // static, like buf below: only the web server's task builds this
  int sn = snprintf(swj, sizeof(swj), ",\"sw\":[");
  const uint32_t swN = g_swN, sw0 = swN > 8 ? swN - 8 : 0;
  for (uint32_t i = sw0; i < swN && sn < (int)sizeof(swj) - 64; i++) {
    const SwStat& w = g_sw[i % 8];
    uint32_t drops = 0;
#if !WS_NO_UDP
    drops = (i + 1 < swN ? g_sw[(i + 1) % 8].drops0 : g_rxDrops) - w.drops0;
#endif
    sn += snprintf(swj + sn, sizeof(swj) - sn, "%s[%u,%u,%lu,%lu,%lu,%lu,%lu]", i == sw0 ? "" : ",", (unsigned)w.from,
                   (unsigned)w.to, (unsigned long)w.saveUs, (unsigned long)w.restoreUs, (unsigned long)w.setUs,
                   (unsigned long)w.firstMs, (unsigned long)drops);
  }
  if (sn < (int)sizeof(swj) - 2) snprintf(swj + sn, sizeof(swj) - sn, "]");
  static char heal[980];
  snprintf(heal, sizeof(heal),
           ",\"resetReason\":\"%s\",\"wifiRejoins\":%lu,\"noServerMs\":%lu,\"prevNoServerMs\":%lu,\"prevRejoins\":%lu"
           ",\"brownStreak\":%lu,\"brownStage\":\"%s\",\"brownWaitS\":%lu,\"gentle\":%s,\"bootStage\":\"%s\",\"txPowerDbm\":%.1f%s",
           why, (unsigned long)g_wifiRejoins, (unsigned long)(nss ? millis() - nss : 0),
           (unsigned long)g_prevSelfRestartMs, (unsigned long)g_prevRejoins,
           (unsigned long)g_brownStreak, g_brownStreak ? bootStageText(g_brownStage) : "",
           (unsigned long)g_brownWaitS, g_gentle ? "true" : "false", bootStageText(s_rtcStage),
           (int)WiFi.getTxPower() / 4.0, swj);
  static char buf[3200];   // off the stack: only the web server's task (loop) builds this
  snprintf(buf, sizeof(buf),
    "{\"connected\":%s,\"contrast\":%d,\"gamma\":%d,\"sharpen\":%u,\"dither\":%s,\"scale\":%u,"
    "\"srcRes\":%u,\"backlight\":%s,\"stats\":%s,\"scanPop\":%s,\"twoFinger\":%u,\"mouse\":%s,"
    "\"deviceFps\":%.1f,\"rssi\":%d,\"kbps\":%u,\"zoom\":%.2f,\"serverTouch\":%s,\"touchesSent\":%lu,"
    "\"touchChip\":\"%s\",\"touchAddr\":%u,\"touchMax\":[%u,%u],"
    "\"cpu0\":%u,\"cpu1\":%u,\"heapFree\":%u,\"heapMin\":%u,\"psramFree\":%u,\"uptime\":%lu,"
    "\"scan\":%s,\"touchX\":%u,\"touchY\":%u,\"serverIp\":\"%s\",\"ip\":\"%s\","
    "\"screen\":%u,\"screenOff\":%s,"
    "\"perf\":[%lu,%lu,%lu,%lu,%lu]%s%s%s%s}",
    g_stats.connected ? "true" : "false",
    g_set.contrast, g_set.gamma, g_set.sharpen, g_set.dither ? "true" : "false", g_set.scaleMode,
    g_set.srcRes, g_set.backlight ? "true" : "false", g_set.stats ? "true" : "false",
    g_set.scanPop ? "true" : "false", g_set.twoFinger, g_set.mouse ? "true" : "false",
    g_stats.fps10 / 10.0, (int)g_stats.rssi, g_stats.kbps, g_zoom100 / 100.0,
    g_serverTouch ? "true" : "false", (unsigned long)g_touchesSent,
    g_touchOk ? s_gtId : "brak", s_gtAddr, s_gtMaxX, s_gtMaxY,
    (unsigned)g_cpuLoad[0], (unsigned)g_cpuLoad[1], (unsigned)ESP.getFreeHeap(),
    (unsigned)ESP.getMinFreeHeap(), (unsigned)ESP.getFreePsram(), (unsigned long)(millis() / 1000),
    g_scanMode ? "true" : "false", (unsigned)g_touchX, (unsigned)g_touchY, g_serverIp, g_ipStr,
    (unsigned)g_screen, g_screenOff ? "true" : "false",
    (unsigned long)g_perfJpegUs, (unsigned long)g_perfJpegN, (unsigned long)g_perfJpegPx,
    (unsigned long)g_perfBlitUs, (unsigned long)g_perfOpenUs,
    udp, lcd, fbs, heal);
  return String(buf);
}

static void handleApiState() {
  portal.send(200, "application/json", settingsStateJson());
}

static void handleApiSet() {
  String key = portal.arg("key");
  long value = portal.arg("value").toInt();
  // A drag's intermediate ticks pass commit=0: the value goes over the link but not to flash,
  // since every NVS write stalls both cores (and here also the LCD for a moment).
  bool commit = portal.arg("commit") != "0";

  if (key == "contrast") {
    value = constrain(value, -64, 64);
    linkSendOpt(OPT_CONTRAST, (int16_t)value);
    g_set.contrast = (int16_t)value;
  } else if (key == "gamma") {
    value = constrain(value, 50, 300);
    linkSendOpt(OPT_GAMMA, (int16_t)value);
    g_set.gamma = (int16_t)value;
  } else if (key == "sharpen") {
    value = constrain(value, 0, 100);
    linkSendOpt(OPT_SHARPEN, (int16_t)value);
    g_set.sharpen = (uint8_t)value;
  } else if (key == "dither") {
    value = value ? 1 : 0;
    linkSendOpt(OPT_DITHER, (int16_t)value);
    g_set.dither = (uint8_t)value;
  } else if (key == "scale") {
    value = constrain(value, 0, 2);
    linkSendOpt(OPT_SCALE_MODE, (int16_t)value);
    g_set.scaleMode = (uint8_t)value;
  } else if (key == "backlight") {
    g_set.backlight = value ? 1 : 0;
    backlightSet(g_set.backlight);
    linkSendOpt(OPT_BRIGHTNESS, g_set.backlight ? 255 : 0);
  } else if (key == "refresh") {
    linkRequestFullRefresh();
  } else if (key == "stats") {
    g_set.stats = value ? 1 : 0;
    g_barDirty = true;
  } else if (key == "scanpop") {
    g_set.scanPop = value ? 1 : 0;
  } else if (key == "twofinger") {
    g_set.twoFinger = value ? 1 : 0;
  } else if (key == "mouse") {
    g_set.mouse = value ? 1 : 0;
    linkSendOpt(OPT_TOUCH_MODE, g_set.mouse);
  } else if (key == "res") {
    // An index into the server's table (Proto.ResTable); the server confirms what it really set.
    value = constrain(value, 0, 6);
    g_set.srcRes = (uint8_t)value;
    linkSendOpt(OPT_SRC_RES, (int16_t)value);
  } else if (key == "dbg") {
    g_dbg = (uint32_t)value;
    portal.send(200, "application/json", settingsStateJson());
    return;
  } else if (key == "view") {
    sendView(VIEW_RESET, 0, 0, 0);
    portal.send(200, "application/json", settingsStateJson());
    return;
  } else if (key == "screenoff") {
    // As the power icon (1) or a touch (0) - for a script, or a test without a finger on the glass.
    screenOffSet(value != 0);
    portal.send(200, "application/json", settingsStateJson());
    return;
  } else if (key == "scan") {
    if ((value != 0) != g_scanMode) {
      if (value) g_scanAuto = false;
      g_scanToggle = true;
    }
    portal.send(200, "application/json", settingsStateJson());
    return;
  } else {
    portal.send(400, "application/json", "{\"ok\":false,\"error\":\"nieznany klucz\"}");
    return;
  }
  if (commit) {
    settingsSave();
    lcdResync();
  }
  portal.send(200, "application/json", settingsStateJson());
}

static void handleApiWifi() {
  String ssid = portal.arg("ssid");
  if (ssid.length() == 0) {
    portal.send(400, "application/json", "{\"ok\":false,\"error\":\"SSID nie moze byc puste\"}");
    return;
  }
  settingsSaveWifi(ssid.c_str(), portal.arg("pass").c_str(), portal.arg("host").c_str());
  snprintf(g_restartMsg, sizeof(g_restartMsg), "Nowa siec WiFi");
  g_restartPending = true;
  portal.send(200, "application/json", "{\"ok\":true}");
}

static void handleApiResetNet() {
  settingsResetNetwork();
  snprintf(g_restartMsg, sizeof(g_restartMsg), "Siec zresetowana");
  g_restartPending = true;
  portal.send(200, "application/json", "{\"ok\":true}");
}

// What is on the glass right now, as a 16-bit BMP - to check the picture without looking.
static void handleScreenshot() {
  const uint32_t rowBytes = LCD_W * 2, dataBytes = rowBytes * LCD_H, hdrBytes = 14 + 40 + 12;
  uint8_t h[14 + 40 + 12] = {0};
  auto w32 = [&](int o, uint32_t v) { h[o] = v; h[o + 1] = v >> 8; h[o + 2] = v >> 16; h[o + 3] = v >> 24; };
  h[0] = 'B'; h[1] = 'M';
  w32(2, hdrBytes + dataBytes);
  w32(10, hdrBytes);
  w32(14, 40);
  w32(18, LCD_W);
  w32(22, (uint32_t)(-LCD_H));           // top-down
  h[26] = 1; h[28] = 16;
  w32(30, 3);                            // BI_BITFIELDS
  w32(34, dataBytes);
  w32(54, 0xF800); w32(58, 0x07E0); w32(62, 0x001F);
  // Large writes with Nagle off: one 1.6 KB write per row, Nagle and Windows' delayed ACKs held
  // the whole picture to about 7 KB/s.
  const int rowsPerChunk = 16;
  static uint16_t* chunk = (uint16_t*)heap_caps_malloc(LCD_W * 2 * rowsPerChunk, MALLOC_CAP_SPIRAM);
  if (!chunk) { portal.send(503, "text/plain", "brak pamieci"); return; }
  portal.client().setNoDelay(true);
  portal.setContentLength(hdrBytes + dataBytes);
  portal.send(200, "image/bmp", "");
  portal.sendContent((const char*)h, sizeof(h));
  const uint16_t* shown = s_fbs[s_fbShown];   // the buffer on show
  for (int y = 0; y < LCD_H; y += rowsPerChunk) {
    const uint16_t* s = shown + (uint32_t)y * LCD_W;
    for (int i = 0; i < LCD_W * rowsPerChunk; i++) chunk[i] = __builtin_bswap16(s[i]);
    portal.sendContent((const char*)chunk, rowBytes * rowsPerChunk);
  }
}

// A finger for testing: x,y (panel pixels), held ms (default 80), sliding to x2,y2 if given.
static void handleApiTouch() {
  int x = constrain(portal.arg("x").toInt(), 0, LCD_W - 1);
  int y = constrain(portal.arg("y").toInt(), 0, LCD_H - 1);
  int x2 = portal.hasArg("x2") ? constrain(portal.arg("x2").toInt(), 0, LCD_W - 1) : x;
  int y2 = portal.hasArg("y2") ? constrain(portal.arg("y2").toInt(), 0, LCD_H - 1) : y;
  int ms = portal.hasArg("ms") ? constrain(portal.arg("ms").toInt(), 20, 10000) : 80;
  portENTER_CRITICAL(&g_simMux);
  g_simX0 = x; g_simY0 = y; g_simX1 = x2; g_simY1 = y2;
  g_simStart = millis();
  g_simMs = ms;
  portEXIT_CRITICAL(&g_simMux);
  portal.send(200, "application/json", "{\"ok\":true}");
}

#if WS_OTA
// Firmware over WiFi, written with the IDF's OTA calls rather than the Update library. Update
// erases each flash sector as the data for it arrives; every erase stops both cores' caches,
// WiFi included, and on this board the stalls added up until the web server gave up waiting
// for data (measured: the upload died at 320 KB, about 9 KB/s). Here everything the image needs
// is erased once at the start, from the request's length, before any of it is read - the PC
// just waits - and the rest is plain writes.
static esp_ota_handle_t       s_ota = 0;
static const esp_partition_t* s_otaPart = nullptr;
static bool                   s_otaOk = false;

static void handleUpdateDone() {
  bool ok = s_otaOk;
  portal.send(ok ? 200 : 500, "application/json", ok ? "{\"ok\":true}" : "{\"ok\":false}");
  if (ok) {
    snprintf(g_restartMsg, sizeof(g_restartMsg), "Nowy firmware");
    g_restartPending = true;
  } else {
    linkSendOpt(OPT_PAUSE, g_screenOff ? 1 : 0);   // a screen that is out stays held (screenOffSet)
  }
  g_otaActive = false;
}

static void handleUpdateUpload() {
  HTTPUpload& up = portal.upload();
  if (up.status == UPLOAD_FILE_START) {
    g_otaActive = true;
    s_otaOk = false;
    linkSendOpt(OPT_PAUSE, 1);   // the picture would only fight the flash writes for the bus
    s_otaPart = esp_ota_get_next_update_partition(nullptr);
    size_t len = portal.clientContentLength();   // the file plus a few hundred bytes of form
    Serial.printf("[ota] %s, %u B, kasuje %s...\n", up.filename.c_str(), (unsigned)len,
                  s_otaPart ? s_otaPart->label : "?");
    if (s_otaPart && len > 0 && len <= s_otaPart->size) {
      esp_err_t e = esp_ota_begin(s_otaPart, len, &s_ota);
      s_otaOk = e == ESP_OK;
      if (!s_otaOk) Serial.printf("[ota] esp_ota_begin: %s\n", esp_err_to_name(e));
    }
    lcdResync();
  } else if (up.status == UPLOAD_FILE_WRITE) {
    if (s_otaOk) {
      esp_err_t e = esp_ota_write(s_ota, up.buf, up.currentSize);
      if (e != ESP_OK) { s_otaOk = false; Serial.printf("[ota] esp_ota_write: %s\n", esp_err_to_name(e)); }
    }
  } else if (up.status == UPLOAD_FILE_END) {
    if (s_otaOk) {
      esp_err_t e = esp_ota_end(s_ota);
      if (e == ESP_OK) e = esp_ota_set_boot_partition(s_otaPart);
      s_otaOk = e == ESP_OK;
      Serial.printf("[ota] koniec: %u B, %s\n", (unsigned)up.totalSize, esp_err_to_name(e));
    }
    s_ota = 0;
    lcdResync();
  } else if (up.status == UPLOAD_FILE_ABORTED) {
    if (s_ota) esp_ota_abort(s_ota);
    s_ota = 0;
    s_otaOk = false;
    g_otaActive = false;
    Serial.println("[ota] przerwane");
    linkSendOpt(OPT_PAUSE, g_screenOff ? 1 : 0);   // a screen that is out stays held (screenOffSet)
    lcdResync();
  }
}
#endif

// ---------------------------------------------------------------- JPEG decode benchmark
//
// POST /api/jpegbench (multipart, one .jpg): how fast this board decodes one whole JPEG - a
// film frame - on one core, on both cores at once, at half scale, from internal RAM and with its
// pixels written to PSRAM. Decides whether "one JPEG per film frame" can reach 30 fps. Test only:
// the picture is paused meanwhile, and two decoders of its own are used, so drawTask's is untouched.

static uint8_t* s_benchBuf = nullptr;
static size_t   s_benchLen = 0;
static const size_t BENCH_MAX = 256 * 1024;

static void handleBenchUpload() {
  HTTPUpload& up = portal.upload();
  if (up.status == UPLOAD_FILE_START) {
    if (!s_benchBuf) s_benchBuf = (uint8_t*)heap_caps_malloc(BENCH_MAX, MALLOC_CAP_SPIRAM | MALLOC_CAP_8BIT);
    s_benchLen = 0;
  } else if (up.status == UPLOAD_FILE_WRITE) {
    if (s_benchBuf && s_benchLen + up.currentSize <= BENCH_MAX) {
      memcpy(s_benchBuf + s_benchLen, up.buf, up.currentSize);
      s_benchLen += up.currentSize;
    }
  }
}

// n decodes of src; the summed time of the decodes alone (open + decode + close), in us.
static uint32_t benchRun(JPEGDEC* d, const uint8_t* src, size_t len, int n, int opt, uint16_t* fb) {
  uint32_t sum = 0;
  for (int i = 0; i < n; i++) {
    uint32_t t0 = micros();
    if (!d->openRAM((uint8_t*)src, (int)len, jpegNoDraw)) return 0;
    d->setPixelType(RGB565_BIG_ENDIAN);
    if (fb) d->setFramebuffer(fb);
    d->decode(0, 0, opt);
    d->close();
    sum += micros() - t0;
    delay(1);   // the idle task must get the core now and then (task watchdog)
  }
  return sum;
}

static uint32_t benchOpen(JPEGDEC* d, const uint8_t* src, size_t len, int n) {
  uint32_t sum = 0;
  for (int i = 0; i < n; i++) {
    uint32_t t0 = micros();
    if (!d->openRAM((uint8_t*)src, (int)len, jpegNoDraw)) return 0;
    d->close();
    sum += micros() - t0;
  }
  return sum;
}

struct BenchArg { JPEGDEC* d; const uint8_t* src; size_t len; int n; uint32_t us; volatile bool done; };

static void benchTask(void* p) {
  BenchArg* a = (BenchArg*)p;
  a->us = benchRun(a->d, a->src, a->len, a->n, 0, nullptr);
  a->done = true;
  vTaskDelete(nullptr);
}

// esp_new_jpeg: n decodes of src (open + header + decode + close each time). Block mode
// decodes 16 lines at a time into `out` and copies each block into `fb`, the way drawTask would
// blit it; full mode writes the whole picture into `out` (16-byte aligned). err: 1 open,
// 2 header, 3 decode.
static uint32_t ejRun(const uint8_t* src, size_t len, int n, bool block, uint8_t* out, uint16_t* fb, int* err) {
  uint32_t sum = 0;
  for (int i = 0; i < n; i++) {
    uint32_t t0 = micros();
    jpeg_dec_config_t cfg = DEFAULT_JPEG_DEC_CONFIG();
    cfg.output_type  = JPEG_PIXEL_FORMAT_RGB565_BE;
    cfg.block_enable = block;
    jpeg_dec_handle_t h = nullptr;
    if (jpeg_dec_open(&cfg, &h) != JPEG_ERR_OK) { *err = 1; return 0; }
    jpeg_dec_io_t io = {};
    io.inbuf = (uint8_t*)src;
    io.inbuf_len = (int)len;
    jpeg_dec_header_info_t info = {};
    if (jpeg_dec_parse_header(h, &io, &info) != JPEG_ERR_OK) { jpeg_dec_close(h); *err = 2; return 0; }
    io.outbuf = out;
    int cnt = 1;
    if (block && jpeg_dec_get_process_count(h, &cnt) != JPEG_ERR_OK) cnt = 0;
    size_t at = 0;
    for (int k = 0; k < cnt; k++) {
      if (jpeg_dec_process(h, &io) != JPEG_ERR_OK) { *err = 3; break; }
      if (block && fb && io.out_size > 0) {
        memcpy((uint8_t*)fb + at, out, io.out_size);
        at += io.out_size;
      }
    }
    jpeg_dec_close(h);
    sum += micros() - t0;
    delay(1);
  }
  return sum;
}

struct EjArg { const uint8_t* src; size_t len; int n; uint8_t* out; uint16_t* fb; uint32_t us; int err; volatile bool done; };

static void ejTask(void* p) {
  EjArg* a = (EjArg*)p;
  a->us = ejRun(a->src, a->len, a->n, true, a->out, a->fb, &a->err);
  a->done = true;
  vTaskDelete(nullptr);
}

// 16-byte aligned; internal RAM when that leaves WiFi plenty, PSRAM otherwise.
static uint8_t* ejAlloc(size_t n, bool* internal) {
  uint8_t* p = nullptr;
  if (ESP.getFreeHeap() > n + 40000)
    p = (uint8_t*)heap_caps_aligned_alloc(16, n, MALLOC_CAP_INTERNAL | MALLOC_CAP_8BIT);
  *internal = p != nullptr;
  if (!p) p = (uint8_t*)heap_caps_aligned_alloc(16, n, MALLOC_CAP_SPIRAM | MALLOC_CAP_8BIT);
  return p;
}

static JPEGDEC* benchNewDecoder() {
  void* m = heap_caps_calloc(1, sizeof(JPEGDEC), MALLOC_CAP_INTERNAL | MALLOC_CAP_8BIT);
  return m ? new (m) JPEGDEC() : nullptr;
}

static void handleBenchDone() {
  if (!s_benchBuf || s_benchLen < 64) {
    portal.send(400, "application/json", "{\"ok\":false,\"error\":\"brak pliku JPEG\"}");
    return;
  }
  uint32_t heap0 = ESP.getFreeHeap();
  JPEGDEC* d1 = benchNewDecoder();
  JPEGDEC* d2 = benchNewDecoder();
  if (!d1 || !d2) {
    if (d1) heap_caps_free(d1);
    if (d2) heap_caps_free(d2);
    portal.send(500, "application/json", "{\"ok\":false,\"error\":\"brak RAM na dekodery\"}");
    return;
  }
  int w = 0, h = 0;
  if (d1->openRAM(s_benchBuf, (int)s_benchLen, jpegNoDraw)) { w = d1->getWidth(); h = d1->getHeight(); d1->close(); }
  linkSendOpt(OPT_PAUSE, 1);
  delay(300);
  const int N = 6;
  const uint8_t* src = s_benchBuf;
  uint32_t tOpen = benchOpen(d1, src, s_benchLen, N);
  uint32_t tOne  = benchRun(d1, src, s_benchLen, N, 0, nullptr);
  uint32_t tHalf = benchRun(d1, src, s_benchLen, N, JPEG_SCALE_HALF, nullptr);
  uint32_t tFb = 0;
  uint16_t* fb = (uint16_t*)heap_caps_aligned_alloc(16, (size_t)w * h * 2, MALLOC_CAP_SPIRAM | MALLOC_CAP_8BIT);
  if (fb) { tFb = benchRun(d1, src, s_benchLen, N, 0, fb); heap_caps_free(fb); }
  // The same file from internal RAM, only when that leaves WiFi plenty of room.
  uint32_t tInt = 0;
  uint8_t* inl = ESP.getFreeHeap() > s_benchLen + 40000
               ? (uint8_t*)heap_caps_malloc(s_benchLen, MALLOC_CAP_INTERNAL | MALLOC_CAP_8BIT) : nullptr;
  if (inl) { memcpy(inl, src, s_benchLen); tInt = benchRun(d1, inl, s_benchLen, N, 0, nullptr); heap_caps_free(inl); }
  // Both cores at once: core 0 in a task of its own, core 1 here.
  BenchArg a = { d2, src, s_benchLen, N, 0, false };
  uint32_t t0 = micros();
  xTaskCreatePinnedToCore(benchTask, "bench", 8192, &a, 2, nullptr, 0);
  uint32_t tMine = benchRun(d1, src, s_benchLen, N, 0, nullptr);
  while (!a.done) delay(1);
  uint32_t tWall = micros() - t0;
  heap_caps_free(d1);
  heap_caps_free(d2);

  // esp_new_jpeg: whole picture into PSRAM; 16-line blocks blitted into PSRAM; blocks on both cores.
  int ejErr = 0;
  uint32_t ejFull = 0, ejBlock = 0, ej0 = 0, ej1 = 0, ejWall = 0;
  bool blkInt1 = false, blkInt2 = false;
  size_t blkBytes = (size_t)w * 16 * 2;
  uint16_t* efb  = (uint16_t*)heap_caps_aligned_alloc(16, (size_t)w * h * 2, MALLOC_CAP_SPIRAM | MALLOC_CAP_8BIT);
  uint16_t* efb2 = (uint16_t*)heap_caps_aligned_alloc(16, (size_t)w * h * 2, MALLOC_CAP_SPIRAM | MALLOC_CAP_8BIT);
  if (efb) ejFull = ejRun(src, s_benchLen, N, false, (uint8_t*)efb, nullptr, &ejErr);
  uint8_t* blk1 = ejAlloc(blkBytes, &blkInt1);
  if (blk1 && efb && !ejErr) ejBlock = ejRun(src, s_benchLen, N, true, blk1, efb, &ejErr);
  uint8_t* blk2 = ejAlloc(blkBytes, &blkInt2);
  if (blk1 && blk2 && efb && efb2 && !ejErr) {
    EjArg e = { src, s_benchLen, N, blk2, efb2, 0, 0, false };
    uint32_t t1 = micros();
    xTaskCreatePinnedToCore(ejTask, "ejbench", 8192, &e, 2, nullptr, 0);
    ej1 = ejRun(src, s_benchLen, N, true, blk1, efb, &ejErr);
    while (!e.done) delay(1);
    ejWall = micros() - t1;
    ej0 = e.us;
    if (e.err) ejErr = 10 + e.err;
  }
  if (blk1) heap_caps_free(blk1);
  if (blk2) heap_caps_free(blk2);
  if (efb) heap_caps_free(efb);
  if (efb2) heap_caps_free(efb2);
  linkSendOpt(OPT_PAUSE, g_screenOff ? 1 : 0);   // a screen that is out stays held (screenOffSet)

  double px = (double)w * h;
  char buf[1100];
  snprintf(buf, sizeof(buf),
    "{\"ok\":true,\"w\":%d,\"h\":%d,\"bytes\":%u,\"n\":%d,\"cpuMHz\":%u,\"heapBefore\":%lu,"
    "\"openUs\":%lu,\"decUs\":%lu,\"decInternalSrcUs\":%lu,\"decToPsramUs\":%lu,\"halfScaleUs\":%lu,"
    "\"dualCore0Us\":%lu,\"dualCore1Us\":%lu,\"dualWallUs\":%lu,"
    "\"mpxOneCore\":%.2f,\"mpxBothCores\":%.2f,"
    "\"ej\":{\"err\":%d,\"fullUs\":%lu,\"blockBlitUs\":%lu,\"blockInternal\":[%s,%s],"
    "\"dualCore0Us\":%lu,\"dualCore1Us\":%lu,\"dualWallUs\":%lu,\"mpxOneCore\":%.2f,\"mpxBothCores\":%.2f}}",
    w, h, (unsigned)s_benchLen, N, (unsigned)getCpuFrequencyMhz(), (unsigned long)heap0,
    (unsigned long)(tOpen / N), (unsigned long)(tOne / N), (unsigned long)(tInt / N),
    (unsigned long)(tFb / N), (unsigned long)(tHalf / N),
    (unsigned long)(a.us / N), (unsigned long)(tMine / N), (unsigned long)tWall,
    tOne ? px * N / tOne : 0.0,
    (a.us && tMine) ? px * N / a.us + px * N / tMine : 0.0,
    ejErr, (unsigned long)(ejFull / N), (unsigned long)(ejBlock / N),
    blkInt1 ? "true" : "false", blkInt2 ? "true" : "false",
    (unsigned long)(ej0 / N), (unsigned long)(ej1 / N), (unsigned long)ejWall,
    ejBlock ? px * N / ejBlock : 0.0,
    (ej0 && ej1) ? px * N / ej0 + px * N / ej1 : 0.0);
  portal.send(200, "application/json", buf);
}

static const char SETTINGS_HTML[] PROGMEM = R"HTML(
<!doctype html><html lang=pl><head><meta charset=utf-8>
<meta name=viewport content="width=device-width, initial-scale=1">
<title>Waveshare Monitor</title>
<style>
body{font:15px system-ui,sans-serif;background:#111;color:#eee;margin:0 auto;padding:20px;max-width:520px}
h1{font-size:18px;margin:0 0 4px}
h2{font-size:15px;margin-top:28px}
.sub{color:#999;font-size:13px;margin-bottom:18px}
.row{margin:16px 0}
.row label{display:flex;justify-content:space-between;margin-bottom:6px}
.row .val{color:#f5c518;font-variant-numeric:tabular-nums}
input[type=range]{width:100%}
select,button,input[type=text],input[type=password],input[type=file]{width:100%;padding:10px;border-radius:8px;
  border:1px solid #444;background:#1c1c1c;color:#eee;font-size:15px;box-sizing:border-box}
button{background:#f5c518;color:#111;font-weight:600;border:0;margin-top:4px}
.danger{background:#772222;color:#eee}
.link{display:block;padding:12px;border-radius:8px;background:#f5c518;color:#111;font-weight:600;text-align:center;text-decoration:none;margin-bottom:10px}
.link2{background:#2a2a2a;color:#eee}
.toggle{display:flex;align-items:center;justify-content:space-between;gap:12px}
.status{padding:10px 12px;border-radius:8px;background:#1c1c1c;font-size:13px;margin-bottom:16px;line-height:1.6}
.dot{display:inline-block;width:8px;height:8px;border-radius:50%;margin-right:6px}
.on{background:#3fb950}.off{background:#f85149}
.note{color:#888;font-size:12px;margin-top:6px;line-height:1.5}
</style></head><body>
<a id=skaner class=link style="display:none">Skaner SDRoxide</a>
<a href="/api/screen.bmp" target=_blank class="link link2">Podgląd ekranu panelu</a>
<h1>Waveshare Monitor</h1>
<div class=sub>Ustawienia obrazu i dotyku</div>
<div class=status id=status>-</div>

<!-- The settings of the panel's settings screen and the Tuya devices: drawn here by the
     server's own script (http://server:7804/panel.js), loaded once the server is known. -->
<div id=serwer></div>

<h2>Panel</h2>
<div class=row><label>Skalowanie</label><select id=scale>
<option value=0>dopasuj</option><option value=1>rozciągnij</option>
<option value=2>1:1 (podąża za kursorem)</option></select></div>
<div class=row><label>Rozdzielczość ekranu panelu</label><select id=res>
<option value=6>640x360 (największe ikony i tekst)</option>
<option value=4>800x448 (piksel w piksel)</option>
<option value=5>1024x576</option>
<option value=0>1280x720</option>
<option value=1>1366x768</option>
<option value=2>1600x900</option>
<option value=3>1920x1080</option></select>
<div class=note>Działa, gdy serwer tworzy dla panelu osobny ekran Windows (wirtualny monitor). Przy kopii zwykłego monitora jego rozdzielczość się nie zmienia.</div></div>
<div class=note>Sterowanie palcem (wyżej): dotyk Windows: stuknięcie = klik, przytrzymanie = prawy klik, przeciągnięcie = przeciąganie.
Gładzik: przesuwanie palcem przesuwa kursor, stuknięcie = klik lewym tam, gdzie jest kursor, dwa stuknięcia = podwójny klik, stuknięcie i od razu przesunięcie = przeciąganie z wciśniętym lewym, stuknięcie dwoma palcami = prawy klik.</div>
<div class=row><label>Dwa palce na obrazie</label><select id=twofinger>
<option value=0>przybliżanie i przesuwanie obrazu na panelu</option>
<option value=1>wielodotyk do Windows</option></select></div>
<div class=row><button id=view>Cały ekran (cofnij przybliżenie)</button></div>
<div class="row toggle"><label style="margin:0">Podświetlenie</label>
<input type=checkbox id=backlight style="width:20px;height:20px"></div>
<div class="row toggle"><label style="margin:0">Skaner otwiera się sam przy transmisji</label>
<input type=checkbox id=scanpop style="width:20px;height:20px"></div>
<div class="row toggle"><label style="margin:0">Dithering</label>
<input type=checkbox id=dither style="width:20px;height:20px"></div>
<div class=row><button id=refresh>Wymuś pełne odświeżenie</button></div>

<h2>Sieć WiFi</h2>
<div class=sub>Zapisuje i uruchamia panel ponownie w nowej sieci</div>
<div class=row><label>SSID</label><input type=text id=wssid autocomplete=off></div>
<div class=row><label>Hasło</label><input type=password id=wpass autocomplete=off></div>
<div class=row><label>IP serwera <span style="color:#777">(puste = szukaj automatycznie)</span></label>
<input type=text id=whost placeholder=192.168.1.10 autocomplete=off></div>
<div class=row><button id=wsave>Zapisz i uruchom ponownie</button></div>
<div id=wmsg style="font-size:13px;color:#f5c518;min-height:18px"></div>
<div class=row><button id=resetnet class=danger>Resetuj sieć (wróć do konfiguracji)</button></div>

<h2 id=otah>Aktualizacja firmware</h2>
<div class=row id=otarow><input type=file id=otafile accept=".bin"><button id=otago>Wgraj</button>
<div id=otamsg class=note></div></div>

<script>
const $ = id => document.getElementById(id);
let applying = false;

async function refreshState() {
  const r = await fetch('/api/state');
  const s = await r.json();
  $('status').innerHTML = `<span class="dot ${s.connected ? 'on' : 'off'}"></span>` +
    (s.connected ? `połączono z serwerem ${s.serverIp} &middot; ${s.deviceFps} fps &middot; ${s.rssi} dBm &middot; ${s.kbps} kB/s`
                 : 'serwer niepodłączony') +
    `<br>dotyk: ${s.touchChip === 'brak' ? 'nie wykryto kontrolera' : 'GT' + s.touchChip}` +
    (s.connected ? (s.serverTouch ? ', serwer przyjmuje dotyk' : ', <b>serwer nie przyjmuje dotyku</b>') : '') +
    (s.zoom > 1.001 ? ` &middot; przybliżenie x${s.zoom.toFixed(1)}` : '');
  if (!applying) {
    $('dither').checked = s.dither;
    $('backlight').checked = s.backlight;
    $('scanpop').checked = s.scanPop;
    $('scale').value = s.scale;
    $('twofinger').value = s.twoFinger;
    $('res').value = s.srcRes;
  }
  if (s.serverIp) {
    $('skaner').href = `http://${s.serverIp}:7793/`;
    $('skaner').style.display = 'block';
    // The server's part of the page (27.11): the panel's settings screen and the Tuya devices.
    if (!window.srvJs) {
      window.srvJs = 1;
      const sc = document.createElement('script');
      sc.src = `http://${s.serverIp}:7804/panel.js`;
      document.body.appendChild(sc);
    }
  }
}

async function setOpt(key, value, commit = true) {
  await fetch('/api/set', {
    method: 'POST',
    headers: { 'Content-Type': 'application/x-www-form-urlencoded' },
    body: `key=${encodeURIComponent(key)}&value=${encodeURIComponent(value)}` + (commit ? '' : '&commit=0'),
  });
  if (!applying) refreshState();
}

function wireRange(id, key) {
  const el = $(id);
  el.addEventListener('pointerdown', () => { applying = true; });
  el.addEventListener('input', e => setOpt(key, e.target.value, false));
  el.addEventListener('change', () => { applying = false; setOpt(key, el.value, true); });
}

$('dither').addEventListener('change', e => setOpt('dither', e.target.checked ? 1 : 0));
$('backlight').addEventListener('change', e => setOpt('backlight', e.target.checked ? 1 : 0));
$('scanpop').addEventListener('change', e => setOpt('scanpop', e.target.checked ? 1 : 0));
$('scale').addEventListener('change', e => setOpt('scale', e.target.value));
$('twofinger').addEventListener('change', e => setOpt('twofinger', e.target.value));
$('res').addEventListener('change', e => setOpt('res', e.target.value));
$('refresh').addEventListener('click', () => setOpt('refresh', 1));
$('view').addEventListener('click', () => setOpt('view', 1));

$('wsave').addEventListener('click', async () => {
  const ssid = $('wssid').value.trim();
  const msg = $('wmsg');
  if (!ssid) { msg.textContent = 'SSID nie może być puste'; return; }
  msg.textContent = 'Zapisuję i uruchamiam ponownie...';
  const body = `ssid=${encodeURIComponent(ssid)}&pass=${encodeURIComponent($('wpass').value)}` +
               `&host=${encodeURIComponent($('whost').value.trim())}`;
  try {
    const r = await fetch('/api/wifi', { method: 'POST',
      headers: { 'Content-Type': 'application/x-www-form-urlencoded' }, body });
    const j = await r.json();
    msg.textContent = j.ok ? 'Zapisano. Restart...' : (j.error || 'Błąd');
  } catch { msg.textContent = 'Panel już się restartuje...'; }
});

$('resetnet').addEventListener('click', async () => {
  if (!confirm('Wyczyścić sieć WiFi i wrócić do konfiguracji?')) return;
  try { await fetch('/api/resetnet', { method: 'POST' }); } catch {}
  $('wmsg').textContent = 'Restart...';
});

$('otago').addEventListener('click', async () => {
  const f = $('otafile').files[0];
  if (!f) { $('otamsg').textContent = 'Wybierz plik .bin'; return; }
  const fd = new FormData();
  fd.append('firmware', f, f.name);
  $('otamsg').textContent = 'Wgrywam ' + f.name + '...';
  try {
    const r = await fetch('/update', { method: 'POST', body: fd });
    const j = await r.json();
    $('otamsg').textContent = j.ok ? 'Wgrano. Panel uruchamia się ponownie.' : 'Błąd wgrywania';
  } catch { $('otamsg').textContent = 'Błąd połączenia'; }
});

fetch('/update', { method: 'OPTIONS' }).then(r => { if (r.status === 404) { $('otah').style.display = 'none'; $('otarow').style.display = 'none'; } });
refreshState();
setInterval(refreshState, 1500);
</script>
</body></html>
)HTML";

static void startSettingsWeb() {
  portal.on("/", []() { portal.send_P(200, "text/html", SETTINGS_HTML); });
  portal.on("/api/state", handleApiState);
  portal.on("/api/set", HTTP_POST, handleApiSet);
  portal.on("/api/wifi", HTTP_POST, handleApiWifi);
  portal.on("/api/resetnet", HTTP_POST, handleApiResetNet);
  portal.on("/api/screen.bmp", HTTP_GET, handleScreenshot);
  portal.on("/api/touch", HTTP_POST, handleApiTouch);
  portal.on("/api/jpegbench", HTTP_POST, handleBenchDone, handleBenchUpload);
#if WS_OTA
  portal.on("/update", HTTP_OPTIONS, []() { portal.send(204); });
  portal.on("/update", HTTP_POST, handleUpdateDone, handleUpdateUpload);
#endif
  portal.onNotFound([]() { portal.send(404, "text/plain", "not found"); });
  portal.begin();
}

// ---------------------------------------------------------------- setup

// No WiFi: there is no BOOT button to hold on this board (GPIO0 is a data line of the panel),
// so the way into the settings portal is a button on the glass.
static void wifiFailedScreen() {
  splash("Brak WiFi", g_set.ssid, "restart za 10 s", 1);
  const int bx = LCD_W / 2 - 180, by = 360, bw = 360, bh = 80;
  gfx.fillRoundRect(bx, by, bw, bh, 12, 0x3A0C);
  gfx.setFont(&fonts::FreeSansBold18pt7b);
  gfx.setTextDatum(textdatum_t::middle_center);
  gfx.setTextColor(TFT_WHITE, 0x3A0C);
  gfx.drawString("USTAWIENIA WIFI", LCD_W / 2, by + bh / 2);
  uint32_t t0 = millis();
  TouchPoint p[TOUCH_MAX];
  while (millis() - t0 < 10000) {
    int n = g_touchOk ? touchRead(p, TOUCH_MAX) : -1;
    if (n > 0 && p[0].x >= bx && p[0].x < bx + bw && p[0].y >= by - 20 && p[0].y < by + bh + 20)
      runProvisioning();
    delay(20);
  }
  ESP.restart();
}

void setup() {
  Serial.begin(WS_SERIAL_BAUD);
  // Power dips (see "Power dips" at the top). RTC memory holds garbage after a real power-up.
  esp_reset_reason_t rr = esp_reset_reason();
  bool pwrValid = s_rtcPwrMagic == PWR_MAGIC && rr != ESP_RST_POWERON;
  if (!pwrValid) { s_rtcBrownStreak = 0; s_rtcStage = 0; s_rtcBrownStage = 0; s_rtcBrownWaitS = 0; }
  if (rr == ESP_RST_BROWNOUT) {
    s_rtcBrownStreak = s_rtcBrownStreak + 1;
    s_rtcBrownStage = s_rtcStage;
    uint32_t n = s_rtcBrownStreak - 1;
    uint32_t waitS = n < 4 ? (3u << n) : 30u;   // 3, 6, 12, 24, then 30 s
    s_rtcBrownWaitS = waitS;
    s_rtcStage = 0;
    s_rtcPwrMagic = PWR_MAGIC;
    Serial.printf("[zasilanie] spadek napiecia nr %lu pod rzad (przerwal etap: %s) - czekam %lu s\n",
                  (unsigned long)s_rtcBrownStreak, bootStageText(s_rtcBrownStage), (unsigned long)waitS);
    // Backlight off for the wait: the expander may have kept its outputs through the dip.
    Wire.begin(I2C_PIN_SDA, I2C_PIN_SCL, 400000);
    Wire.beginTransmission(CH422G_CMD_SET);
    Wire.write(0x01);
    Wire.endTransmission();
    ch422gWrite(s_exio);   // its start value: panel and touch out of reset, backlight off
    Serial.flush();
    // The streak lives in RTC memory. The ESP32-S3 keeps it through deep sleep anyway (no separate
    // power switch for it in IDF 5.5: these two are compiled out there); on a chip that has one, keep it on.
#if SOC_PM_SUPPORT_RTC_SLOW_MEM_PD
    esp_sleep_pd_config(ESP_PD_DOMAIN_RTC_SLOW_MEM, ESP_PD_OPTION_ON);
#endif
#if SOC_PM_SUPPORT_RTC_FAST_MEM_PD
    esp_sleep_pd_config(ESP_PD_DOMAIN_RTC_FAST_MEM, ESP_PD_OPTION_ON);
#endif
    esp_sleep_enable_timer_wakeup((uint64_t)waitS * 1000000ULL);
    esp_deep_sleep_start();
  }
  if (rr == ESP_RST_DEEPSLEEP && pwrValid && s_rtcBrownStreak > 0) {
    g_gentle = true;   // the start after the wait
    g_txPower = WIFI_TX_GENTLE;
  } else {
    s_rtcBrownStreak = 0;   // any other start ends a streak
  }
  g_brownStreak = s_rtcBrownStreak;
  g_brownStage = s_rtcBrownStage;
  g_brownWaitS = s_rtcBrownWaitS;
  bootStage(BOOT_START);
  if (g_gentle)
    Serial.printf("[zasilanie] lagodny start po %lu spadkach napiecia (ostatni przerwal etap: %s)\n",
                  (unsigned long)g_brownStreak, bootStageText(g_brownStage));

  // A restart of the panel's own (netTask: no server for 3 minutes) left its reason in RTC memory.
  // Not tied to ESP_RST_SW: on this board a restart after an update over WiFi reports ESP_RST_WDT.
  // The magic is cleared on every start and written only just before the panel's own restart.
  if (s_rtcMagic == RTC_MAGIC && esp_reset_reason() != ESP_RST_POWERON) {
    g_prevSelfRestartMs = s_rtcSelfRestartMs;
    g_prevRejoins = s_rtcRejoins;
  }
  s_rtcMagic = 0;
  s_rtcSelfRestartMs = 0;
  s_rtcRejoins = 0;
  settingsLoad();
  barLutBuild();
  g_vsyncSem = xSemaphoreCreateBinary();

  g_touchOk = boardInit();
  Serial.printf("[plytka] CH422G %s, GT911 %s (adres 0x%02X, id %s, %ux%u)\n",
                s_exioOk ? "ok" : "BRAK", g_touchOk ? "ok" : "BRAK", s_gtAddr, s_gtId, s_gtMaxX, s_gtMaxY);

  g_fb = lcdInit();
  if (!g_fb) {
    Serial.println("[lcd] nie udalo sie uruchomic panelu RGB (PSRAM?) - restart za 5 s");
    delay(5000);
    ESP.restart();
  }
  gfx.setBuffer(g_fb, LCD_W, LCD_H, 16);
  gfx.fillScreen(TFT_BLACK);
  g_iconSpr.setPsram(false);
  g_iconSpr.setColorDepth(16);
  g_iconSpr.createSprite(28, 28);
  // Before any task draws: every drawing into the frame buffers is under it.
  g_fbLock = xSemaphoreCreateMutex();
  g_wcMux = xSemaphoreCreateMutex();
  Serial.printf("[lcd] bufory ekranu: %u\n", (unsigned)s_nfbs);
  bootStage(BOOT_LCD);
  if (g_gentle) delay(500);      // after a power dip: the panel's start, then a pause, then the backlight
  backlightSet(g_set.backlight);
  bootStage(BOOT_LIGHT);

  if (strlen(g_set.ssid) == 0) runProvisioning();

  splash("Waveshare Monitor", "Laczenie z WiFi...", g_set.ssid, 1);
  if (g_gentle) delay(1500);     // ... and the backlight's inrush settled before WiFi's calibration
  bootStage(BOOT_WIFI);
  WiFi.mode(WIFI_STA);
  WiFi.setTxPower(g_txPower);
  WiFi.setSleep(false);
  WiFi.onEvent([](WiFiEvent_t event, WiFiEventInfo_t info) {
    if (event == ARDUINO_EVENT_WIFI_STA_DISCONNECTED) {
      g_lastWifiReason = info.wifi_sta_disconnected.reason;
      Serial.printf("WiFi STA rozlaczone, powod=%d\n", g_lastWifiReason);
    }
  });
  WiFi.begin(g_set.ssid, g_set.pass);
  uint32_t t0 = millis();
  while (WiFi.status() != WL_CONNECTED && millis() - t0 < 20000) delay(200);
  if (WiFi.status() != WL_CONNECTED) wifiFailedScreen();
  // Again now: joining the AP resets the limit (1.12.2026: set only before begin(), it read 20 dBm).
  WiFi.setTxPower(g_txPower);
  bootStage(BOOT_WIFI_UP);

  snprintf(g_ipStr, sizeof(g_ipStr), "%s", WiFi.localIP().toString().c_str());
  splash("Waveshare Monitor", g_ipStr, "szukam serwera...", 2);

#if !WS_NO_WEB
  startSettingsWeb();
#endif

  upQ   = xQueueCreate(32, sizeof(UpMsg));
  uiQ   = xQueueCreate(16, sizeof(UiEvt));
  freeQ = xQueueCreate(WS_STRIP_BUFFERS, sizeof(int8_t));
#if !WS_NO_UDP
  drawQ = xQueueCreate(WS_STRIP_BUFFERS + 2 + DG_SLOTS, sizeof(StripJob));
#else
  drawQ = xQueueCreate(WS_STRIP_BUFFERS + 2, sizeof(StripJob));
#endif
  scratch = (uint8_t*)heap_caps_malloc(MAX_STRIP_BYTES, MALLOC_CAP_SPIRAM);
  g_stage = (uint16_t*)heap_caps_aligned_alloc(16, MAX_STRIP_BYTES, MALLOC_CAP_INTERNAL | MALLOC_CAP_8BIT);
  if (!scratch || !g_stage) { splash("Brak RAM", "bufory", nullptr, 1); for (;;) delay(1000); }
  for (int i = 0; i < WS_STRIP_BUFFERS; i++) {
    pool[i] = (uint8_t*)heap_caps_malloc(MAX_STRIP_BYTES + 2, MALLOC_CAP_SPIRAM);
    if (!pool[i]) { splash("Brak RAM", "bufory paskow", nullptr, 1); for (;;) delay(1000); }
    int8_t slot = i;
    xQueueSend(freeQ, &slot, 0);
  }

  // The bar is the way to the scanner page, so it is there from the start, server or not.
  barPaintAll();

  xTaskCreatePinnedToCore(netTask,   "net",   8192, nullptr, 3, nullptr, 0);
  xTaskCreatePinnedToCore(drawTask,  "draw",  8192, nullptr, 4, nullptr, 1);
  xTaskCreatePinnedToCore(touchTask, "touch", 4096, nullptr, 5, nullptr, 1);

#if !WS_NO_UDP
  // PSRAM since the film decoders came (26.11): they need the internal RAM, and a datagram is
  // only ever copied in once and read once.
  dgRing  = (uint8_t*)heap_caps_malloc((size_t)DG_SLOTS * DG_MAX_BYTES, MALLOC_CAP_SPIRAM | MALLOC_CAP_8BIT);
  dgFreeQ = xQueueCreate(DG_SLOTS, sizeof(int8_t));
  if (dgRing && dgFreeQ && g_fbLock) {
    for (int i = 0; i < DG_SLOTS; i++) {
      int8_t slot = i;
      xQueueSend(dgFreeQ, &slot, 0);
    }
    bool filmOk = true;
    for (int b = 0; b < FILM_MAX_BANDS && filmOk; b++)
      for (int s = 0; s < FILM_SLOTS && filmOk; s++) {
        g_film[b][s].mem = (uint8_t*)heap_caps_malloc(FILM_BUF_BYTES, MALLOC_CAP_SPIRAM | MALLOC_CAP_8BIT);
        filmOk = g_film[b][s].mem != nullptr;
      }
    filmQ[0] = xQueueCreate(FILM_MAX_BANDS, sizeof(FilmJob));
    filmQ[1] = xQueueCreate(FILM_MAX_BANDS, sizeof(FilmJob));
    // Page flipping (see "frame buffers"): the tile versions of the three buffers, the presenter.
    if (s_nfbs >= 3) {
      for (int k = 0; k < 3; k++)
        g_tver[k] = (uint32_t*)heap_caps_calloc(TILES_X * TILES_Y, sizeof(uint32_t), MALLOC_CAP_SPIRAM);
      g_flipSem = xSemaphoreCreateBinary();
      presentQ = xQueueCreate(2, sizeof(uint8_t));
      if (!g_tver[0] || !g_tver[1] || !g_tver[2] || !g_flipSem || !presentQ) {
        Serial.println("[film] brak pamieci na przelaczanie buforow - film prosto na ekran");
        g_tver[0] = nullptr;
      } else {
        xTaskCreatePinnedToCore(filmPresentTask, "filmshow", 4096, nullptr, 6, nullptr, 1);
        Serial.println("[film] 3 bufory ekranu: klatki filmu podmieniane w calosci");
        // The APRS screen's waterfalls at an even pace (13.12): beside the net task, above it.
        g_wfqCodes = (uint8_t*)heap_caps_malloc(WFQ_N * WS_W, MALLOC_CAP_SPIRAM | MALLOC_CAP_8BIT);
        g_wfqRgb = (uint16_t*)heap_caps_malloc(WS_W * 2, MALLOC_CAP_SPIRAM | MALLOC_CAP_8BIT);
        g_wfqRow = (uint8_t*)heap_caps_malloc(WS_W, MALLOC_CAP_SPIRAM | MALLOC_CAP_8BIT);
        if (g_wfqCodes && g_wfqRgb && g_wfqRow && g_wcMux && g_vsyncSem &&
            xTaskCreatePinnedToCore(wfPresentTask, "wfshow", 3072, nullptr, 5, nullptr, 0) == pdPASS) {
          g_wfqOn = true;
          Serial.println("[wodospad] APRS: rowne tempo, podmiana bufora");
        }
      }
    }
    if (filmOk && filmQ[0] && filmQ[1]) {
      xTaskCreatePinnedToCore(filmTask, "film0", 6144, (void*)0, 2, &g_filmTask[0], 0);
      xTaskCreatePinnedToCore(filmTask, "film1", 6144, (void*)1, 2, &g_filmTask[1], 1);
      g_filmReady = true;
    } else {
      Serial.println("[film] brak pamieci na bufory pasow - film idzie stara droga");
    }
    // Above lwIP's own task (18, core 0): the UDP socket holds only 6 datagrams
    // (CONFIG_LWIP_UDP_RECVMBOX_SIZE), WiFi hands them over in bursts, and at priority 5 this
    // task only ran once lwIP had posted the whole burst - the rest were dropped (27.11: ~3%
    // of datagrams, a film frame in six incomplete). Its work per datagram is a copy.
    xTaskCreatePinnedToCore(udpRxTask, "udp", 4096, nullptr, 19, nullptr, 0);
  } else {
    Serial.println("[udp] brak RAM na bufory datagramow - zostaje TCP");
  }
#endif
  Serial.printf("[start] RAM wolny %u B, PSRAM wolny %u B\n", (unsigned)ESP.getFreeHeap(), (unsigned)ESP.getFreePsram());
}

void loop() {
  if (!(g_dbg & 4)) sampleCpuLoad();
  // Diagnostics: WiFi off for 60 s, to see whether it is what disturbs the LCD.
  static uint32_t wifiOffAt = 0;
  if ((g_dbg & 16) && !wifiOffAt) {
    delay(300);   // let the answer to /api/set leave first
    wifiOffAt = millis();
    WiFi.disconnect(true);
    WiFi.mode(WIFI_OFF);
  } else if (wifiOffAt && millis() - wifiOffAt >= 60000) {
    wifiOffAt = 0;
    g_dbg = g_dbg & ~16u;
    WiFi.mode(WIFI_STA);
    WiFi.setTxPower(g_txPower);   // a fresh WiFi start forgets the limit
    WiFi.setSleep(false);
    WiFi.begin(g_set.ssid, g_set.pass);
  }
#if !WS_NO_WEB
  portal.handleClient();
#endif
  delay(10);
}
