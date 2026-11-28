// Persisted user settings (NVS namespace "wsmon"), so the monitor comes back up as it was left.
#pragma once
#include <Preferences.h>
#include "protocol.h"

struct Settings {
  uint8_t  backlight  = 1;    // on/off: this board switches the backlight through the CH422G, no PWM
  int16_t  contrast   = 0;    // server-side LUT, -64..64
  int16_t  gamma      = 100;  // server-side LUT exponent x100
  uint8_t  sharpen    = 0;    // server-side unsharp mask, 0..100
  uint8_t  scaleMode  = 0;    // 0 fit, 1 stretch, 2 one-to-one pan
  uint8_t  srcRes     = 0;    // index into the server's resolution table (virtual monitor only)
  uint8_t  dither     = 0;
  uint8_t  stats      = 0;    // fps / kB/s / RSSI in the bottom bar
  uint8_t  scanPop    = 1;    // the scanner page opens by itself for a transmission
  uint8_t  twoFinger  = 0;    // 0: two fingers zoom and pan the picture; 1: they go to Windows
  uint8_t  mouse      = 0;    // 0: one finger is a Windows touch; 1: it drives the mouse pointer

  char ssid[33] = {0};
  char pass[65] = {0};
  char host[41] = {0};  // empty means "find the server over UDP broadcast"
};

extern Settings g_set;

inline void settingsLoad() {
  Preferences p;
  if (!p.begin("wsmon", true)) return;
  g_set.backlight  = p.getUChar("bl",  g_set.backlight);
  g_set.contrast   = p.getShort("con", g_set.contrast);
  g_set.gamma      = p.getShort("gam", g_set.gamma);
  g_set.sharpen    = p.getUChar("shp", g_set.sharpen);
  g_set.scaleMode  = p.getUChar("scl", g_set.scaleMode);
  g_set.srcRes     = p.getUChar("res", g_set.srcRes);
  g_set.dither     = p.getUChar("dit", g_set.dither);
  g_set.stats      = p.getUChar("sta", g_set.stats);
  g_set.scanPop    = p.getUChar("pop", g_set.scanPop);
  g_set.twoFinger  = p.getUChar("tf2", g_set.twoFinger);
  g_set.mouse      = p.getUChar("mou", g_set.mouse);
  p.getString("ssid", g_set.ssid, sizeof(g_set.ssid));
  p.getString("pass", g_set.pass, sizeof(g_set.pass));
  p.getString("host", g_set.host, sizeof(g_set.host));
  p.end();
}

inline void settingsSave() {
  Preferences p;
  if (!p.begin("wsmon", false)) return;
  p.putUChar("bl",  g_set.backlight);
  p.putShort("con", g_set.contrast);
  p.putShort("gam", g_set.gamma);
  p.putUChar("shp", g_set.sharpen);
  p.putUChar("scl", g_set.scaleMode);
  p.putUChar("res", g_set.srcRes);
  p.putUChar("dit", g_set.dither);
  p.putUChar("sta", g_set.stats);
  p.putUChar("pop", g_set.scanPop);
  p.putUChar("tf2", g_set.twoFinger);
  p.putUChar("mou", g_set.mouse);
  p.end();
}

inline void settingsSaveWifi(const char* ssid, const char* pass, const char* host) {
  Preferences p;
  if (!p.begin("wsmon", false)) return;
  p.putString("ssid", ssid);
  p.putString("pass", pass);
  p.putString("host", host);
  p.end();
}

// Wipes the WiFi credentials and the manual server address, so the next boot falls into the
// provisioning portal instead of retrying whatever was typed in wrong.
inline void settingsResetNetwork() {
  Preferences p;
  if (!p.begin("wsmon", false)) return;
  p.putString("ssid", "");
  p.putString("pass", "");
  p.putString("host", "");
  p.end();
}
