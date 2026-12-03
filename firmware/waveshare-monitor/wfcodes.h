// Coded waterfalls (MSG_WFLUT / MSG_WFLINE8 / MSG_WFIMAGE8, 3.12): see "coded waterfalls" in
// waveshare-monitor.ino. In a header of its own for the same reason as film.h: the Arduino builder
// puts its generated function prototypes above the sketch's own type definitions, and wcSlot(),
// wcRow() and wcRedraw() take a WfCodes.
#pragma once
#include <stdint.h>

struct WfCodes {
  uint16_t x, y, w, h;   // canvas rectangle, as the server names it
  uint8_t* buf;          // h rows of w codes (PSRAM), a ring: row `top` is the newest
  uint16_t top;
  uint32_t cap;          // bytes buf holds
  uint16_t lut[256];     // RGB565 as the frame buffer holds it
  bool used;
  // Shown stretched (MSG_WFVIEW, two fingers zooming): screen column i takes kept column tidx[i]
  // (0xFFFF: none, the background). A new picture (MSG_WFIMAGE8) ends it.
  bool tview;
  uint16_t* tidx;        // PSRAM, w entries
};

// A spectrum line the panel draws itself (MSG_SPECLINE, 3.12): its background (a gradient with grid rows
// and upright marks - the filter's edges, the tuned frequency), the line as drawn now per column.
#define SPEC_MAX_GRID  16
#define SPEC_MAX_MARKS 6
struct SpecLine {
  uint16_t x, y, w, h;                 // canvas rectangle, as the server names it
  uint8_t  rgb[4][3];                  // line, gradient top, gradient bottom, grid
  uint8_t  nGrid, nMarks;
  uint16_t gy[SPEC_MAX_GRID];
  uint16_t mx[SPEC_MAX_MARKS];
  uint8_t  mw[SPEC_MAX_MARKS], mrgb[SPEC_MAX_MARKS][3];
  int16_t* lo;                         // PSRAM, w entries: the line's rows per column as on the glass (lo > hi: none)
  int16_t* hi;
  uint16_t cap;
  bool used, valid;
};
