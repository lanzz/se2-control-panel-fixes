"""Generates the plugin's icons (Assets/*.png): Control Panel "collapse all" / "expand all", inventory "sort".

Matches the game's MainMenuData\\UI\\Terminal\\show-icon.png: 256x256, transparent background,
colour #94AFB6 (its centre pixel). Anti-aliased by supersampling; colour stays constant and
coverage goes into alpha (straight alpha, standard PNG). The sort icon is drawn smaller (64x64),
as it is shown at about 17 px.

Run: python make-icons.py   (writes next to this script; standard library only)
"""
import math
import os
import struct
import zlib

SIZE = 256
COLOUR = (148, 175, 182)   # show-icon.png centre pixel
LINE_THICKNESS = 8         # full-width horizontal line through the middle
TRIANGLE_SIDE = 100        # equilateral triangles
ORIGINS = (0.25, 0.75)     # vertical position of each triangle's origin, as a fraction of SIZE
ORIGIN_FROM_BASE = (1 / 3 + 1 / 2) / 2   # origin's distance from the base, as a fraction of the
                                         # height: midway between the centroid (1/3) and half (1/2)
SAMPLES = 8                # supersampling per axis

CENTRE = SIZE / 2
LINE_TOP = CENTRE - LINE_THICKNESS / 2
LINE_BOTTOM = CENTRE + LINE_THICKNESS / 2
TRI_HEIGHT = TRIANGLE_SIDE * math.sqrt(3) / 2


def triangle(apex_y, base_y):
    """Equilateral triangle centred horizontally: apex at apex_y, base at base_y."""
    half = TRIANGLE_SIDE / 2
    return [(CENTRE, apex_y), (CENTRE - half, base_y), (CENTRE + half, base_y)]


def inside_triangle(x, y, tri):
    (x1, y1), (x2, y2), (x3, y3) = tri
    d1 = (x - x2) * (y1 - y2) - (x1 - x2) * (y - y2)
    d2 = (x - x3) * (y2 - y3) - (x2 - x3) * (y - y3)
    d3 = (x - x1) * (y3 - y1) - (x3 - x1) * (y - y1)
    neg = d1 < 0 or d2 < 0 or d3 < 0
    pos = d1 > 0 or d2 > 0 or d3 > 0
    return not (neg and pos)


def triangle_at(origin_y, points_down):
    """Equilateral triangle whose origin (ORIGIN_FROM_BASE of the height from the base) is at origin_y."""
    to_base = TRI_HEIGHT * ORIGIN_FROM_BASE
    to_apex = TRI_HEIGHT - to_base
    if points_down:
        return triangle(origin_y + to_apex, origin_y - to_base)
    return triangle(origin_y - to_apex, origin_y + to_base)


def shapes(pointing_to_line):
    upper, lower = (SIZE * c for c in ORIGINS)
    # collapse: upper points down and lower points up (towards the line); expand: the reverse
    return [triangle_at(upper, points_down=pointing_to_line), triangle_at(lower, points_down=not pointing_to_line)]


def render(tris):
    rows = []
    step = 1 / SAMPLES
    for py in range(SIZE):
        row = bytearray()
        for px in range(SIZE):
            hits = 0
            for sy in range(SAMPLES):
                y = py + (sy + 0.5) * step
                in_line = LINE_TOP <= y < LINE_BOTTOM
                for sx in range(SAMPLES):
                    x = px + (sx + 0.5) * step
                    if in_line or any(inside_triangle(x, y, t) for t in tris):
                        hits += 1
            alpha = round(255 * hits / (SAMPLES * SAMPLES))
            row += bytes(COLOUR + (alpha,)) if alpha else b"\0\0\0\0"
        rows.append(bytes(row))
    return rows


# Sort icon, in 64x64 units: three bars getting shorter, and a small down arrow on their right.
SORT_SIZE = 64
SORT_BARS = ((4, 8, 42, 16), (4, 28, 32, 36), (4, 48, 22, 56))   # left, top, right, bottom
SORT_SHAFT = (49, 8, 55, 46)
SORT_HEAD = [(52, 58), (42, 44), (62, 44)]


def in_sort_icon(x, y):
    return (any(l <= x < r and t <= y < b for l, t, r, b in SORT_BARS + (SORT_SHAFT,))
            or inside_triangle(x, y, SORT_HEAD))


def render_sort():
    rows = []
    for py in range(SORT_SIZE):
        row = bytearray()
        for px in range(SORT_SIZE):
            hits = sum(in_sort_icon(px + (sx + 0.5) / SAMPLES, py + (sy + 0.5) / SAMPLES)
                       for sy in range(SAMPLES) for sx in range(SAMPLES))
            alpha = round(255 * hits / (SAMPLES * SAMPLES))
            row += bytes(COLOUR + (alpha,)) if alpha else b"\0\0\0\0"
        rows.append(bytes(row))
    return rows


def write_png(path, rows):
    raw = b"".join(b"\0" + r for r in rows)

    def chunk(kind, data):
        return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data) & 0xFFFFFFFF)

    with open(path, "wb") as f:
        f.write(b"\x89PNG\r\n\x1a\n"
                + chunk(b"IHDR", struct.pack(">IIBBBBB", len(rows[0]) // 4, len(rows), 8, 6, 0, 0, 0))
                + chunk(b"IDAT", zlib.compress(raw, 9))
                + chunk(b"IEND", b""))


if __name__ == "__main__":
    here = os.path.dirname(os.path.abspath(__file__))
    for name, to_line in (("collapse-all.png", True), ("expand-all.png", False)):
        write_png(os.path.join(here, name), render(shapes(to_line)))
        print("wrote", name)
    write_png(os.path.join(here, "sort.png"), render_sort())
    print("wrote sort.png")
