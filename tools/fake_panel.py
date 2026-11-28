#!/usr/bin/env python3
"""Udawany panel Waveshare (800x448) do testu serwera bez płytki.

Łączy się z serwerem ws-monitor-serwer jak prawdziwy panel (HELLO 800x448), odbiera klatki po
TCP (nie oferuje UDP), dekoduje paski tak jak firmware (SOLID/RAW/RLE/PAL1/PAL4/JPEG), potwierdza
każdą klatkę i zapisuje to, co panel by pokazał, do PNG. Umie też wysłać gest dwoma palcami
(MSG_VIEW) i - tylko na wyraźne życzenie - dotyk (MSG_TOUCHES), który serwer wstrzyknie do
Windows, więc kliknie naprawdę.

Przykłady:
  py -3 fake_panel.py --port 7798 --save pelny.png
  py -3 fake_panel.py --port 7798 --zoom 2.5 --save zoom.png
"""
import argparse
import io
import socket
import struct
import sys
import time

import numpy as np
from PIL import Image

W, H = 800, 448
TILE = 16

MSG_HELLO, MSG_ACK, MSG_OPT, MSG_TOUCHES, MSG_VIEW = 0x01, 0x02, 0x04, 0x09, 0x0A
MSG_CONFIG, MSG_FRAME, MSG_OPTACK, MSG_TEXT = 0x81, 0x82, 0x83, 0x84
MSG_JPEGTABLES, MSG_TRANSPORT, MSG_SCAN, MSG_SCANPOP = 0x85, 0x86, 0x87, 0x88
OPT_REFRESH, OPT_ZOOM = 8, 12
VIEW_BEGIN, VIEW_UPDATE, VIEW_END, VIEW_RESET = 0, 1, 2, 3
SCAN_MSG_BYTES = 1 + 2 * (1 + 2 + 32 + 16)


def rgb565_to_rgb(v):
    """v: numpy uint16 array of RGB565 values -> (..., 3) uint8."""
    r = ((v >> 11) & 0x1F).astype(np.uint16)
    g = ((v >> 5) & 0x3F).astype(np.uint16)
    b = (v & 0x1F).astype(np.uint16)
    return np.stack([(r << 3) | (r >> 2), (g << 2) | (g >> 4), (b << 3) | (b >> 2)], axis=-1).astype(np.uint8)


class Panel:
    def __init__(self, host, port):
        self.sock = socket.create_connection((host, port), timeout=10)
        self.sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        self.screen = np.zeros((H, W, 3), np.uint8)
        self.tables = b""
        self.frames = 0
        self.strips = {}
        self.zoom = 100
        self.config = None
        self.texts = []
        # HELLO: proto 4, 800x448, free heap, reset reason 1 (power on)
        self.send(struct.pack("<BBHHIB", MSG_HELLO, 4, W, H, 200000, 1))
        self.send(struct.pack("<BBh", MSG_OPT, OPT_REFRESH, 1))

    def send(self, b):
        self.sock.sendall(b)

    def recv(self, n):
        buf = bytearray()
        while len(buf) < n:
            chunk = self.sock.recv(n - len(buf))
            if not chunk:
                raise ConnectionError("serwer zamknal polaczenie")
            buf += chunk
        return bytes(buf)

    def view(self, phase, cx=0, cy=0, dist=0):
        self.send(struct.pack("<BBHHH", MSG_VIEW, phase, cx, cy, dist))

    def touches(self, contacts, cancel=False):
        body = b"".join(struct.pack("<BHH", i, x, y) for i, x, y in contacts)
        self.send(struct.pack("<BBB", MSG_TOUCHES, 1 if cancel else 0, len(contacts)) + body)

    def decode(self, mode, data, w, h):
        px = w * h
        if mode == 0:    # SOLID
            v = struct.unpack(">H", data[:2])[0]
            return rgb565_to_rgb(np.full(px, v, np.uint16)).reshape(h, w, 3)
        if mode == 1:    # RAW
            return rgb565_to_rgb(np.frombuffer(data, ">u2").astype(np.uint16)).reshape(h, w, 3)
        if mode == 2:    # RLE
            out = np.zeros(px, np.uint16)
            p = o = 0
            while p + 3 <= len(data) and o < px:
                n = data[p]
                v = struct.unpack(">H", data[p + 1:p + 3])[0]
                p += 3
                n = min(n, px - o)
                out[o:o + n] = v
                o += n
            return rgb565_to_rgb(out).reshape(h, w, 3)
        if mode == 3:    # PAL1
            pal = np.array(struct.unpack(">2H", data[:4]), np.uint16)
            bits = np.unpackbits(np.frombuffer(data[4:], np.uint8))[:px]
            return rgb565_to_rgb(pal[bits]).reshape(h, w, 3)
        if mode == 4:    # PAL4
            n = data[0]
            pal = np.array(struct.unpack(f">{n}H", data[1:1 + 2 * n]) + (0,) * (16 - n), np.uint16)
            nib = np.frombuffer(data[1 + 2 * n:], np.uint8)
            idx = np.empty(nib.size * 2, np.uint8)
            idx[0::2] = nib >> 4
            idx[1::2] = nib & 0x0F
            return rgb565_to_rgb(pal[idx[:px]]).reshape(h, w, 3)
        if mode == 5:    # JPEG scan: the header is rebuilt exactly as the firmware does
            sof = bytes([0xFF, 0xC0, 0x00, 17, 8, h >> 8, h & 0xFF, w >> 8, w & 0xFF,
                         3, 1, 0x22, 0, 2, 0x11, 1, 3, 0x11, 1])
            sos = bytes([0xFF, 0xDA, 0x00, 12, 3, 1, 0x00, 2, 0x11, 3, 0x11, 0, 63, 0])
            jpg = b"\xFF\xD8" + self.tables + sof + sos + data + b"\xFF\xD9"
            return np.asarray(Image.open(io.BytesIO(jpg)).convert("RGB"))[:h, :w]
        raise ValueError(f"nieznany tryb {mode}")

    def pump(self, seconds):
        end = time.time() + seconds
        self.sock.settimeout(0.5)
        while time.time() < end:
            try:
                t = self.recv(1)[0]
            except socket.timeout:
                continue
            self.sock.settimeout(10)
            if t == MSG_CONFIG:
                self.config = struct.unpack("<HHBBB", self.recv(7))
            elif t == MSG_TEXT:
                n = struct.unpack("<H", self.recv(2))[0]
                self.texts.append(self.recv(n).decode("utf-8", "replace"))
            elif t == MSG_JPEGTABLES:
                n = struct.unpack("<H", self.recv(2))[0]
                self.tables = self.recv(n)
            elif t == MSG_OPTACK:
                key, val = struct.unpack("<Bh", self.recv(3))
                if key == OPT_ZOOM:
                    self.zoom = val
            elif t == MSG_TRANSPORT:
                self.recv(5)
            elif t == MSG_SCAN:
                self.recv(SCAN_MSG_BYTES)
            elif t == MSG_SCANPOP:
                self.recv(1)
            elif t == MSG_FRAME:
                seq, count, _ = struct.unpack("<IHI", self.recv(10))
                for _ in range(count):
                    x, y, w, h, mode, ln = struct.unpack("<HHHHBI", self.recv(13))
                    data = self.recv(ln)
                    if x + w > W or y + h > H:
                        raise ValueError(f"pasek poza ekranem: {x},{y} {w}x{h}")
                    self.screen[y:y + h, x:x + w] = self.decode(mode, data, w, h)
                    self.strips[mode] = self.strips.get(mode, 0) + 1
                self.frames += 1
                self.send(struct.pack("<BIHH", MSG_ACK, seq, 5, 300))
            else:
                raise ValueError(f"nieznana wiadomosc 0x{t:02X}")
            self.sock.settimeout(0.5)

    def save(self, path):
        Image.fromarray(self.screen).save(path)


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--host", default="127.0.0.1")
    ap.add_argument("--port", type=int, default=7798)
    ap.add_argument("--seconds", type=float, default=4)
    ap.add_argument("--save", default="panel.png")
    ap.add_argument("--zoom", type=float, default=0, help="po pierwszym obrazie: gest dwoma palcami do tego powiekszenia")
    ap.add_argument("--at", default="400,224", help="srodek gestu, piksele panelu")
    args = ap.parse_args()

    p = Panel(args.host, args.port)
    p.pump(args.seconds)
    print(f"CONFIG {p.config}, tekst {p.texts}, klatek {p.frames}, paski wg trybu {p.strips}")
    p.save(args.save)
    print(f"zapisano {args.save}")
    if args.zoom > 1:
        cx, cy = (int(v) for v in args.at.split(","))
        d0 = 100
        p.view(VIEW_BEGIN, cx, cy, d0)
        for k in range(1, 11):     # spreading the fingers over ~0.3 s
            p.view(VIEW_UPDATE, cx, cy, int(d0 * (1 + (args.zoom - 1) * k / 10)))
            p.pump(0.03)
        p.view(VIEW_END, cx, cy, int(d0 * args.zoom))
        p.pump(args.seconds)
        zpath = args.save.replace(".png", "_zoom.png")
        p.save(zpath)
        print(f"powiekszenie wg serwera x{p.zoom / 100:.2f}, klatek {p.frames}; zapisano {zpath}")
        p.view(VIEW_RESET)
        p.pump(args.seconds)
        rpath = args.save.replace(".png", "_reset.png")
        p.save(rpath)
        print(f"po CALY EKRAN x{p.zoom / 100:.2f}; zapisano {rpath}")


if __name__ == "__main__":
    sys.exit(main())
