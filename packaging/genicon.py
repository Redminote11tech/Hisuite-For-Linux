#!/usr/bin/env python3
"""Generate the HiSuite-Port icon PNG without any dependencies.

Draws a HiSuite-style logo: white disc, blue ring segment, green leaf swirl.
Pure math rasterisation with 4x supersampling. Usage: genicon.py OUT [SIZE]
"""
import math
import struct
import sys
import zlib


def sample(x: float, y: float) -> tuple[int, int, int, int]:
    """Return RGBA coverage for point in [-1,1]^2."""
    r = math.hypot(x, y)

    # outer disc (white with soft blue edge ring)
    if r > 1.0:
        return (0, 0, 0, 0)

    blue = (0x2E, 0x7D, 0xE0)
    green = (0x2E, 0xB1, 0x5C)
    dark = (0x1B, 0x66, 0xB8)

    # blue ring: radius band
    ring = abs(r - 0.82)
    if ring < 0.10:
        # sweep: only part of the ring (from 100° to 350°) is blue
        ang = math.degrees(math.atan2(-y, x)) % 360
        if 100 <= ang <= 355:
            return (*blue, 255)

    # green leaf: crescent formed by two offset circles
    cx1, cy1, r1 = 0.12, 0.10, 0.52     # outer leaf boundary
    cx2, cy2, r2 = 0.26, 0.24, 0.50     # inner cutout
    d1 = math.hypot(x - cx1, y - cy1) - r1
    d2 = math.hypot(x - cx2, y - cy2) - r2
    if d1 <= 0 and d2 >= 0:
        # gradient light→dark green across the leaf
        t = max(0.0, min(1.0, (y + 0.5) / 1.2))
        col = tuple(int(green[i] * (1 - t * 0.45) + dark[i] * 0 + green[i] * 0) for i in range(3))
        col = tuple(int(green[i] - (green[i] - 0x1E) * t * 0.5) for i in range(3))
        return (*col, 255)

    # small blue dot at leaf tip
    if math.hypot(x - 0.62, y - 0.52) < 0.09:
        return (*blue, 255)

    # white body
    return (255, 255, 255, 255)


def render(size: int) -> bytes:
    ss = 4  # supersample
    rows = []
    for py in range(size):
        row = bytearray([0])  # filter type 0
        for px in range(size):
            acc = [0, 0, 0, 0]
            for sy in range(ss):
                for sx in range(ss):
                    x = (px + (sx + 0.5) / ss) / size * 2 - 1
                    y = (py + (sy + 0.5) / ss) / size * 2 - 1
                    c = sample(x, y)
                    for i in range(4):
                        acc[i] += c[i]
            n = ss * ss
            row.extend(bytes(a // n for a in acc))
        rows.append(bytes(row))

    def chunk(tag: bytes, data: bytes) -> bytes:
        return (struct.pack(">I", len(data)) + tag + data +
                struct.pack(">I", zlib.crc32(tag + data) & 0xFFFFFFFF))

    ihdr = struct.pack(">IIBBBBB", size, size, 8, 6, 0, 0, 0)
    idat = zlib.compress(b"".join(rows), 9)
    return (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", ihdr) +
            chunk(b"IDAT", idat) + chunk(b"IEND", b""))


if __name__ == "__main__":
    out = sys.argv[1]
    size = int(sys.argv[2]) if len(sys.argv) > 2 else 256
    with open(out, "wb") as f:
        f.write(render(size))
    print(f"wrote {out} ({size}x{size})")
