// Waveshare ESP32-S3-Touch-LCD-7: the RGB panel, the CH422G I/O expander and the GT911 touch.
// Pin numbers from Waveshare's documentation and the core's board variant
// (variants/waveshare_esp32_s3_touch_lcd_7/pins_arduino.h), which agree.
//
// Included once, from the .ino, so everything here is static.
#pragma once
#include <Arduino.h>
#include <Wire.h>
#include <esp_lcd_panel_ops.h>
#include <esp_lcd_panel_rgb.h>
#include <esp_timer.h>
#include "config.h"

#define LCD_W 800
#define LCD_H 480

// ---------------------------------------------------------------- RGB panel

#define LCD_PIN_HSYNC 46
#define LCD_PIN_VSYNC 3
#define LCD_PIN_DE    5
#define LCD_PIN_PCLK  7

// The panel's 16 colour inputs, in the order of an ordinary little-endian RGB565 word:
// B3..B7 (blue's five bits), G2..G7, R3..R7.
static const int8_t LCD_DATA_LE[16] = {
  14, 38, 18, 17, 10,          // B3 B4 B5 B6 B7
  39, 0, 45, 48, 47, 21,       // G2 G3 G4 G5 G6 G7
  1, 2, 42, 41, 40,            // R3 R4 R5 R6 R7
};

static esp_lcd_panel_handle_t s_panel = nullptr;

// Scan-out health. In bounce-buffer mode an interrupt refills the next few lines from PSRAM;
// when it runs late (a flash write disables the cache, something holds the core), the panel
// shows the previous lines again and the picture jumps by a bounce buffer until the driver
// re-synchronises at the next VSYNC - a visible blink. Such a frame finishes copying later than
// usual after its VSYNC, so the offset between the two events is watched: every frame whose
// offset is more than LCD_LATE_US above the usual one is a hiccup, timed and kept here.
// Two kinds of event are recorded, each with its time:
//  'J' - the VSYNC -> frame-copied offset jumped from one frame to the next by more than
//        LCD_JUMP_US: the copy fell behind (or caught up) during that frame;
//  'V' - a VSYNC interrupt came more than LCD_VLATE_US off the frame period: the core that
//        takes the LCD's interrupts was held off for that long.
#define LCD_JUMP_US  250
#define LCD_VLATE_US 300
#define LCD_PERIOD_US ((int64_t)(LCD_W + 20) * (LCD_H + 20) * 1000000 / WS_PCLK_HZ)
struct LcdStats {
  volatile uint32_t frames, jumps, vlates, maxJumpUs, maxVlateUs;
  volatile int64_t  lastVsyncUs;
  volatile int32_t  prevOffUs;
  volatile uint32_t atMs[16];        // when (ms since boot)
  volatile int32_t  val[16];         // by how much (us, signed)
  volatile char     kind[16];
  volatile uint8_t  head;
};
static LcdStats s_lcd = {};
// Given at every VSYNC.
static SemaphoreHandle_t g_vsyncSem = nullptr;

// Frame buffers (27.11). With three, a film frame is decoded into one the panel is not showing
// and the panel is switched to it whole: esp_lcd_panel_draw_bitmap() given one of the driver's
// own buffers copies nothing, it only makes the next refresh read that buffer (the bounce-buffer
// interrupt takes the new index over when it wraps to the top of a frame). No refresh shows
// half of one frame and half of the next. WS_LCD_FBS 1 = one buffer, drawn into while on show.
#ifndef WS_LCD_FBS
#define WS_LCD_FBS 3
#endif
static uint16_t* s_fbs[3] = { nullptr, nullptr, nullptr };
static uint8_t   s_nfbs = 1;
// The buffer the scan-out reads (taken over at the top of a frame) and the one asked for last;
// they differ while a switch waits for the next refresh.
static volatile uint8_t s_fbShown = 0, s_fbAsked = 0;
// The panel stands upside down (OPT_ROTATE): touch is turned here, the bar by gfx, the picture by the server.
static volatile bool g_rot180 = false;
static SemaphoreHandle_t g_flipSem = nullptr;   // given when a switch has taken effect

static void IRAM_ATTR lcdNote(int64_t now, char kind, int32_t v) {
  uint8_t h = s_lcd.head;
  s_lcd.atMs[h] = (uint32_t)(now / 1000);
  s_lcd.val[h] = v;
  s_lcd.kind[h] = kind;
  s_lcd.head = (h + 1) & 15;
}

static bool IRAM_ATTR lcdOnVsync(esp_lcd_panel_handle_t, const esp_lcd_rgb_panel_event_data_t*, void*) {
  int64_t now = esp_timer_get_time();
  int64_t last = s_lcd.lastVsyncUs;
  s_lcd.lastVsyncUs = now;
  if (last != 0 && s_lcd.frames > 20) {
    int32_t d = (int32_t)(now - last - LCD_PERIOD_US);
    if (d > LCD_VLATE_US || d < -LCD_VLATE_US) {
      s_lcd.vlates = s_lcd.vlates + 1;
      uint32_t a = d < 0 ? -d : d;
      if (a > s_lcd.maxVlateUs) s_lcd.maxVlateUs = a;
      lcdNote(now, 'V', d);
    }
  }
  BaseType_t woken = pdFALSE;
  if (g_vsyncSem) xSemaphoreGiveFromISR(g_vsyncSem, &woken);
  return woken == pdTRUE;
}

static bool IRAM_ATTR lcdOnFrameCopied(esp_lcd_panel_handle_t, const esp_lcd_rgb_panel_event_data_t*, void*) {
  // The driver has just taken the asked-for buffer over for the next frame: from here on the
  // previous one is not read any more.
  BaseType_t woken = pdFALSE;
  uint8_t asked = s_fbAsked;
  if (asked != s_fbShown) {
    s_fbShown = asked;
    if (g_flipSem) xSemaphoreGiveFromISR(g_flipSem, &woken);
  }
  int64_t now = esp_timer_get_time();
  int64_t v = s_lcd.lastVsyncUs;
  s_lcd.frames = s_lcd.frames + 1;
  if (v == 0 || now - v > 100000) return woken == pdTRUE;
  int32_t off = (int32_t)(now - v);
  int32_t prev = s_lcd.prevOffUs;
  s_lcd.prevOffUs = off;
  if (prev == 0 || s_lcd.frames < 20) return woken == pdTRUE;
  int32_t d = off - prev;
  if (d > LCD_JUMP_US || d < -LCD_JUMP_US) {
    s_lcd.jumps = s_lcd.jumps + 1;
    uint32_t a = d < 0 ? -d : d;
    if (a > s_lcd.maxJumpUs) s_lcd.maxJumpUs = a;
    lcdNote(now, 'J', d);
  }
  return woken == pdTRUE;
}

// Asks for buffer k to be shown from the next refresh on (see s_fbs). Not from an interrupt.
static void lcdShow(uint8_t k) {
  if (k >= s_nfbs) return;
  esp_lcd_panel_draw_bitmap(s_panel, 0, 0, LCD_W, LCD_H, s_fbs[k]);
  s_fbAsked = k;
}

// Starts the panel and returns its frame buffer (LCD_W x LCD_H x 16 bit, in PSRAM), or nullptr.
//
// The data lines go to the peripheral with their two bytes exchanged (LCD_DATA_OUTn drives the
// pin of colour bit n^8). The peripheral reads the frame buffer as little-endian 16-bit words,
// so with the lines crossed over it shows a buffer of *big-endian* RGB565 correctly - which is
// the order the protocol carries colours in, the order JPEGDEC writes with RGB565_BIG_ENDIAN,
// and LovyanGFX's own 16-bit sprite format. Not one pixel ever has to be byte-swapped.
// (Arduino_GFX's RGB panel offers the same thing as "useBigEndian".)
static uint16_t* lcdInit() {
  esp_lcd_rgb_panel_config_t cfg;
  memset(&cfg, 0, sizeof(cfg));
  cfg.clk_src = LCD_CLK_SRC_DEFAULT;
  cfg.timings.pclk_hz           = WS_PCLK_HZ;
  cfg.timings.h_res             = LCD_W;
  cfg.timings.v_res             = LCD_H;
  // Waveshare's values for this panel (Arduino RGB demo, waveshare_lcd_port.h).
  cfg.timings.hsync_pulse_width = 4;
  cfg.timings.hsync_back_porch  = 8;
  cfg.timings.hsync_front_porch = 8;
  cfg.timings.vsync_pulse_width = 4;
  cfg.timings.vsync_back_porch  = 8;
  cfg.timings.vsync_front_porch = 8;
  cfg.timings.flags.pclk_active_neg = WS_PCLK_ACTIVE_NEG;
  cfg.data_width            = 16;
  cfg.bits_per_pixel        = 16;
  cfg.num_fbs               = WS_LCD_FBS;
  cfg.bounce_buffer_size_px = WS_BOUNCE_LINES * LCD_W;
  cfg.dma_burst_size        = 64;
  cfg.hsync_gpio_num = LCD_PIN_HSYNC;
  cfg.vsync_gpio_num = LCD_PIN_VSYNC;
  cfg.de_gpio_num    = LCD_PIN_DE;
  cfg.pclk_gpio_num  = LCD_PIN_PCLK;
  cfg.disp_gpio_num  = -1;   // DISP is on the CH422G (EXIO2)
  for (int n = 0; n < 16; n++) cfg.data_gpio_nums[n] = LCD_DATA_LE[n ^ 8];
  cfg.flags.fb_in_psram = 1;

  if (esp_lcd_new_rgb_panel(&cfg, &s_panel) != ESP_OK) {
    // Not enough PSRAM for three: one buffer, the old way.
    if (WS_LCD_FBS == 1) return nullptr;
    cfg.num_fbs = 1;
    if (esp_lcd_new_rgb_panel(&cfg, &s_panel) != ESP_OK) return nullptr;
  }
  esp_lcd_rgb_panel_event_callbacks_t cbs;
  memset(&cbs, 0, sizeof(cbs));
  cbs.on_vsync = lcdOnVsync;
  cbs.on_frame_buf_complete = lcdOnFrameCopied;
  esp_lcd_rgb_panel_register_event_callbacks(s_panel, &cbs, nullptr);
  if (esp_lcd_panel_reset(s_panel) != ESP_OK || esp_lcd_panel_init(s_panel) != ESP_OK) return nullptr;
  void* fb[3] = { nullptr, nullptr, nullptr };
  if (cfg.num_fbs == 3) {
    if (esp_lcd_rgb_panel_get_frame_buffer(s_panel, 3, &fb[0], &fb[1], &fb[2]) != ESP_OK) return nullptr;
    s_nfbs = 3;
  } else {
    if (esp_lcd_rgb_panel_get_frame_buffer(s_panel, 1, &fb[0]) != ESP_OK) return nullptr;
    s_nfbs = 1;
  }
  for (int i = 0; i < 3; i++) s_fbs[i] = (uint16_t*)fb[i];
  return s_fbs[0];
}

// Re-synchronises the scan-out. Flash writes (NVS, an update) stop the bounce-buffer interrupt,
// which leaves the picture shifted until the driver catches up at a VSYNC; this does it at once.
static void lcdResync() {
  if (s_panel) esp_lcd_rgb_panel_restart(s_panel);
}

// ---------------------------------------------------------------- I2C: CH422G + GT911

#define I2C_PIN_SDA 8
#define I2C_PIN_SCL 9
#define TP_PIN_INT  4

// One bus for the expander, the touch controller and the I2C header. Touch polls it from its
// own task while the settings page may switch the backlight from the web server's task.
static SemaphoreHandle_t s_i2cLock = nullptr;

struct I2cGuard {
  I2cGuard()  { xSemaphoreTake(s_i2cLock, portMAX_DELAY); }
  ~I2cGuard() { xSemaphoreGive(s_i2cLock); }
};

// CH422G: an I2C expander whose "addresses" are commands. 0x24 sets the system parameter byte
// (bit 0: IO0-IO7 are push-pull outputs), 0x38 writes the eight outputs.
#define CH422G_CMD_SET   0x24
#define CH422G_CMD_WR_IO 0x38

#define EXIO_TP_RST  (1 << 1)   // GT911 reset, active low
#define EXIO_DISP    (1 << 2)   // backlight enable
#define EXIO_LCD_RST (1 << 3)   // panel reset, active low
#define EXIO_SD_CS   (1 << 4)   // microSD chip select, active low (unused: high)
#define EXIO_USB_SEL (1 << 5)   // 0: GPIO19/20 on the native USB port, 1: on the CAN transceiver

static uint8_t s_exio = EXIO_TP_RST | EXIO_LCD_RST | EXIO_SD_CS;   // backlight off until there is a picture
static bool    s_exioOk = false;

static bool ch422gWrite(uint8_t v) {
  Wire.beginTransmission(CH422G_CMD_WR_IO);
  Wire.write(v);
  bool ok = Wire.endTransmission() == 0;
  if (ok) s_exio = v;
  return ok;
}

static void backlightSet(bool on) {
  I2cGuard g;
  ch422gWrite(on ? (s_exio | EXIO_DISP) : (s_exio & ~EXIO_DISP));
}

// GT911. Its address is chosen by the level of INT while RESET rises: low gives 0x5D.
static uint8_t  s_gtAddr = 0;
static uint16_t s_gtMaxX = LCD_W, s_gtMaxY = LCD_H;
static char     s_gtId[5] = {0};

static bool gtRead(uint16_t reg, uint8_t* buf, uint8_t n) {
  Wire.beginTransmission(s_gtAddr);
  Wire.write((uint8_t)(reg >> 8));
  Wire.write((uint8_t)(reg & 0xFF));
  if (Wire.endTransmission(false) != 0) return false;
  if (Wire.requestFrom(s_gtAddr, n) != n) return false;
  for (uint8_t i = 0; i < n; i++) buf[i] = (uint8_t)Wire.read();
  return true;
}

static bool gtWrite8(uint16_t reg, uint8_t v) {
  Wire.beginTransmission(s_gtAddr);
  Wire.write((uint8_t)(reg >> 8));
  Wire.write((uint8_t)(reg & 0xFF));
  Wire.write(v);
  return Wire.endTransmission() == 0;
}

static bool i2cProbe(uint8_t addr) {
  Wire.beginTransmission(addr);
  return Wire.endTransmission() == 0;
}

// Brings up the bus, the expander (panel out of reset, backlight still off) and the touch
// controller. Returns whether the GT911 answered; the picture works without it.
static bool boardInit() {
  s_i2cLock = xSemaphoreCreateMutex();
  Wire.begin(I2C_PIN_SDA, I2C_PIN_SCL, 400000);

  Wire.beginTransmission(CH422G_CMD_SET);
  Wire.write(0x01);
  s_exioOk = Wire.endTransmission() == 0;
  ch422gWrite(s_exio);

  // GT911 reset, the way Waveshare's examples do it: reset low, INT low, reset high with INT
  // still low (address 0x5D), then INT handed over to the controller as its output.
  pinMode(TP_PIN_INT, OUTPUT);
  digitalWrite(TP_PIN_INT, LOW);
  ch422gWrite(s_exio & ~EXIO_TP_RST);
  delay(20);
  ch422gWrite(s_exio | EXIO_TP_RST);
  delay(10);
  pinMode(TP_PIN_INT, INPUT);
  delay(80);

  for (uint8_t a : { (uint8_t)0x5D, (uint8_t)0x14 })
    if (i2cProbe(a)) { s_gtAddr = a; break; }
  if (!s_gtAddr) return false;

  uint8_t id[4] = {0};
  if (gtRead(0x8140, id, 4)) {
    // "911" plus a NUL; anything unprintable is replaced, since it ends up in JSON.
    for (int i = 0; i < 4 && id[i]; i++) s_gtId[i] = isalnum(id[i]) ? (char)id[i] : '?';
  }
  // Its configured resolution: 0x8048 (x max) and 0x804A (y max), little-endian.
  uint8_t c[4];
  if (gtRead(0x8048, c, 4)) {
    uint16_t mx = c[0] | (c[1] << 8), my = c[2] | (c[3] << 8);
    if (mx >= 100 && mx <= 4096 && my >= 100 && my <= 4096) { s_gtMaxX = mx; s_gtMaxY = my; }
  }
  gtWrite8(0x814E, 0);   // drop any report from before the reset
  return true;
}

struct TouchPoint { uint8_t tid; uint16_t x, y; };

// One look at the controller. Returns -1 when it has no new report (the contacts are as they
// were), otherwise the number of contacts now down, written to pts in panel pixels.
static int touchRead(TouchPoint* pts, int max) {
  if (!s_gtAddr) return -1;
  I2cGuard g;
  uint8_t st;
  if (!gtRead(0x814E, &st, 1)) return -1;
  if (!(st & 0x80)) return -1;            // buffer not ready: nothing new since the last look
  int n = st & 0x0F;
  if (n > 5) n = 5;
  if (n > max) n = max;
  uint8_t buf[5 * 8];
  bool ok = n == 0 || gtRead(0x814F, buf, n * 8);
  gtWrite8(0x814E, 0);                    // hand the buffer back to the controller
  if (!ok) return -1;
  for (int i = 0; i < n; i++) {
    const uint8_t* p = buf + i * 8;
    uint32_t x = p[1] | (p[2] << 8), y = p[3] | (p[4] << 8);
#if WS_TOUCH_SWAP_XY
    uint32_t t = x; x = y; y = t;
    x = x * LCD_W / s_gtMaxY;
    y = y * LCD_H / s_gtMaxX;
#else
    x = x * LCD_W / s_gtMaxX;
    y = y * LCD_H / s_gtMaxY;
#endif
    if (x >= LCD_W) x = LCD_W - 1;
    if (y >= LCD_H) y = LCD_H - 1;
#if WS_TOUCH_MIRROR_X
    x = LCD_W - 1 - x;
#endif
#if WS_TOUCH_MIRROR_Y
    y = LCD_H - 1 - y;
#endif
    if (g_rot180) { x = LCD_W - 1 - x; y = LCD_H - 1 - y; }
    pts[i] = { p[0], (uint16_t)x, (uint16_t)y };
  }
  return n;
}
