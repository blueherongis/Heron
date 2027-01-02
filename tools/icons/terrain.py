#!/usr/bin/env python3
# Calculates the land in the topography icons: python3 tools/icons/terrain.py
#
# It builds a small height surface from a few round hills, looks at it from above and in front, and prints the outline of
# the land and its true contour lines. To change the land, edit the hills below, run this and paste the result into T1, T2
# and T3 in icon_drawings.py. Only this script needs numpy and matplotlib; make_icons.py works without them.
import numpy as np
import matplotlib
matplotlib.use('Agg')
import matplotlib.pyplot as plt

# Each hill: x on the icon, depth from 0 (rear) to 2 (front), height in pixels, radius. A negative height is a valley.
# Then the heights of the contour lines, and y of the front and of the side corners of the tile.
LAND = {
    'T1': ([(6.3, .95, 4.8, 3.6), (17.7, .95, 8, 3.8), (12, 1.1, 1.6, 3), (12, 0, -4, 3)], [1.3, 3.5], 20.5, 15.2),
    'T2': ([(6.3, .95, 6.5, 3.6), (17, .9, 10.5, 4), (12, 1.1, 1.6, 3), (12, 0, -4, 3)], [1.5, 4.6], 17.5, 12.2),
    'T3': ([(6, .95, 2.6, 4), (18, 1, 3.8, 4.2), (12, 1.2, .8, 3), (12, 0, -2, 3)], [1.1], 20.5, 15.2),
}


def terrain(hills, levels, y_front, y_side):
    """Returns the outline of the land and its contour lines as SVG paths."""
    half = y_front - y_side          # half the height of the tile on the icon
    y_back = y_side - half
    xs, depths, ys = np.linspace(1.5, 22.5, 211), np.linspace(0, 2, 801), np.arange(0, 22, .1)
    seen = np.full((len(ys), len(xs)), np.nan)   # the height of the land that is visible at each spot of the icon
    top = []
    for i, x in enumerate(xs):
        w = (x - 12) / 10.5
        d = depths[(depths >= abs(w) - 1e-9) & (depths <= 2 - abs(w) + 1e-9)]   # the part of the tile on this column
        edge = np.clip(np.minimum(1 - (d + w) / 2, 1 - (d - w) / 2) / .28, 0, 1)
        edge = edge * edge * (3 - 2 * edge)      # the land runs down to the tile at the two front edges
        z = edge * sum(h * np.exp(-(((x - hx) / r) ** 2 + ((d - hd) * half / (r * .55)) ** 2)) for hx, hd, h, r in hills)
        y = y_back + d * half - z
        for a in range(len(d) - 1):              # from rear to front, so nearer land covers what is behind it
            lo, hi = sorted((y[a], y[a + 1]))
            seen[(ys >= lo - .06) & (ys <= hi + .06), i] = z[a]
        top.append(y.min())
    path = lambda points: 'M' + 'L'.join(f'{a:.2f} {b:.2f}' for a, b in points)
    lines = plt.contour(xs, ys, np.ma.masked_invalid(seen), levels=levels).allsegs
    plt.close()
    return (path(list(zip(xs[::5], top[::5]))) + f'L12 {y_front}Z',
            ''.join(path(s[::4]) for level in lines for s in level if len(s) > 12))   # without the tiny pieces


if __name__ == '__main__':
    for name, land in LAND.items():
        outline, contours = terrain(*land)
        print(f'{name}=({outline!r},\n    {contours!r})')
