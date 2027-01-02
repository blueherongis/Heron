#!/usr/bin/env python3
# Draws all component icons again: python3 tools/icons/make_icons.py
#
# It writes an SVG of every icon to tools/icons/svg and a 24 x 24 pixel PNG to Heron/Resources/Icons. Only the PNGs go
# into Heron.gha. It needs Google Chrome, which turns the drawings into pixels. Set CHROME if it is somewhere else.
import os, re, struct, subprocess, tempfile, zlib
from icon_drawings import ICONS, draw

HERE = os.path.dirname(os.path.abspath(__file__))
SVG = os.path.join(HERE, "svg")
PNG = os.path.join(HERE, "..", "..", "Heron", "Resources", "Icons")
CHROME = os.environ.get("CHROME", "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome")
COLUMNS, SIZE = 12, 24   # icons per row on the sheet that Chrome draws, and pixels per icon


def file_name(component):
    """'Get REST Raster' -> 'icon_get_rest_raster', also the name of the icon in Resources.resx."""
    return "icon_" + re.sub("[^a-z0-9]+", "_", component.lower()).strip("_")


def read_png(path):
    """The rows of a PNG with 8-bit red, green, blue and alpha, which is what Chrome makes."""
    data = open(path, "rb").read()
    i, packed = 8, b""
    while i < len(data):
        n, = struct.unpack(">I", data[i:i + 4])
        kind, body = data[i + 4:i + 8], data[i + 8:i + 8 + n]
        i += 12 + n
        if kind == b"IHDR":
            w, h, bits, color = struct.unpack(">IIBB", body[:10])
            assert (bits, color) == (8, 6), "expected a PNG with transparency"
        if kind == b"IDAT":
            packed += body
    raw, line = zlib.decompress(packed), w * 4
    rows, above = [], bytearray(line)
    for y in range(h):
        # Each row is stored as the difference to its neighbors, in one of five ways
        way, row = raw[y * (line + 1)], bytearray(raw[y * (line + 1) + 1:(y + 1) * (line + 1)])
        for x in range(line):
            a = row[x - 4] if x >= 4 else 0
            b = above[x]
            c = above[x - 4] if x >= 4 else 0
            if way == 4:
                e = a + b - c
                add = min((abs(e - a), 0, a), (abs(e - b), 1, b), (abs(e - c), 2, c))[2]
            else:
                add = (0, a, b, (a + b) // 2)[way]
            row[x] = (row[x] + add) & 255
        rows.append(row)
        above = row
    return rows


def save_png(rows, x, y, path):
    """Cuts one icon out of the sheet and saves it."""
    raw = b"".join(b"\0" + bytes(rows[y + j][x * 4:(x + SIZE) * 4]) for j in range(SIZE))
    part = lambda kind, body: struct.pack(">I", len(body)) + kind + body + struct.pack(">I", zlib.crc32(kind + body))
    with open(path, "wb") as f:
        f.write(b"\x89PNG\r\n\x1a\n" + part(b"IHDR", struct.pack(">IIBBBBB", SIZE, SIZE, 8, 6, 0, 0, 0))
                + part(b"pHYs", struct.pack(">IIB", 2835, 2835, 1))   # 72 dpi, like Heron's older icons
                + part(b"IDAT", zlib.compress(raw, 9)) + part(b"IEND", b""))


icons = [(file_name(t[0]), draw(t)) for group in ICONS.values() for t in group]
os.makedirs(SVG, exist_ok=True)
os.makedirs(PNG, exist_ok=True)
with tempfile.TemporaryDirectory() as temp:
    # One page with every icon at its real size, so Chrome has to start only once
    page = "<body style='margin:0'><style>svg{width:24px;height:24px;display:block}div{position:absolute}</style>"
    for i, (name, svg) in enumerate(icons):
        page += f"<div style='left:{i % COLUMNS * SIZE}px;top:{i // COLUMNS * SIZE}px'>{svg}</div>"
    open(os.path.join(temp, "sheet.html"), "w").write(page)
    subprocess.run([CHROME, "--headless", "--disable-gpu", "--default-background-color=00000000", "--window-size=400,400",
                    f"--user-data-dir={temp}/profile", f"--screenshot={temp}/sheet.png", f"file://{temp}/sheet.html"],
                   check=True, capture_output=True)
    rows = read_png(os.path.join(temp, "sheet.png"))
for i, (name, svg) in enumerate(icons):
    with open(os.path.join(SVG, name + ".svg"), "w") as f:
        f.write(svg)
    save_png(rows, i % COLUMNS * SIZE, i // COLUMNS * SIZE, os.path.join(PNG, name + ".png"))
print(len(icons), "icons")
