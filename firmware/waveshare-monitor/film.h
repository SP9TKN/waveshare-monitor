// Film band buffers (DG_FILM): see "film bands" in waveshare-monitor.ino. In a header of its own
// because the Arduino builder puts its generated function prototypes above the sketch's own
// type definitions, and filmDecode() takes a FilmBuf.
#pragma once
#include <stdint.h>

struct FilmBuf {
  uint8_t*         mem;      // PSRAM: header reserve, scan, EOI
  volatile uint8_t state;    // 0 free, 1 collecting (udpRxTask), 2 with a decoder
  uint16_t         frame;
  uint8_t          frags, got;
  uint32_t         mask;
  uint16_t         scanLen;
  uint8_t          tx, ty, tw, th;
  uint32_t         seq;      // the band's earliest fragment: newer than everything sent before it
  uint8_t          half;     // DG_FLAG_FILM_HALF: a half-size scan, doubled when drawn
  uint8_t          flags;    // its datagrams' flags: the screen it was drawn for (DG_FLAG_SCREEN, 13.12)
};

// back: the film back buffer the band is decoded into (FILM_DIRECT: straight onto the screen),
// idx: its place in that buffer's present list.
struct FilmJob { uint8_t band, slot, back, idx; };
#define FILM_DIRECT 0xFF
