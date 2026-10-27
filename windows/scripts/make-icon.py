# SPDX-License-Identifier: GPL-3.0-only
#
# Draws the MegaGlass icon (docs/logo.svg: a white cloud on a red rounded square) into
# src/MegaGlass/Assets: MegaGlass.ico (16-256 px) and the PNGs of the window and the tray.
# Requires Pillow: python -m pip install pillow
import math
import os
import sys

from PIL import Image, ImageDraw

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
ASSETS = os.path.join(ROOT, "src", "MegaGlass", "Assets")
SCALE = 16  # supersampling: drawn at 1152 px, then reduced
VIEW = (18, 18, 72)  # the SVG viewBox: x, y, size


def arc_points(start, end, r, large, sweep, steps=96):
    """The points of an SVG elliptical arc with equal radii (endpoint parameterization)."""
    (x1, y1), (x2, y2) = start, end
    dx, dy = (x1 - x2) / 2, (y1 - y2) / 2
    d2 = dx * dx + dy * dy
    r = max(r, math.sqrt(d2))
    factor = math.sqrt(max(0.0, (r * r - d2) / d2))
    if large == sweep:
        factor = -factor
    cx = factor * dy + (x1 + x2) / 2
    cy = -factor * dx + (y1 + y2) / 2
    a1 = math.atan2(y1 - cy, x1 - cx)
    a2 = math.atan2(y2 - cy, x2 - cx)
    delta = a2 - a1
    if sweep and delta < 0:
        delta += 2 * math.pi
    if not sweep and delta > 0:
        delta -= 2 * math.pi
    return [(cx + r * math.cos(a1 + delta * i / steps), cy + r * math.sin(a1 + delta * i / steps)) for i in range(steps + 1)]


def cloud():
    points = []
    points += arc_points((38.46, 69.12), (39.33, 52.37), 8.4, 1, 1)
    points += arc_points((39.33, 52.37), (63.93, 47.73), 12.6, 0, 1)
    points += arc_points((63.93, 47.73), (67.02, 69.12), 10.92, 1, 1)
    return points


def draw(size, tile=True):
    big = size * SCALE
    unit = big / VIEW[2]

    def map_point(p):
        return ((p[0] - VIEW[0]) * unit, (p[1] - VIEW[1]) * unit)

    image = Image.new("RGBA", (big, big), (0, 0, 0, 0))
    if tile:
        # The diagonal gradient #FF3B30 > #D21F24 > #8E0B10.
        stops = [(0.0, (0xFF, 0x3B, 0x30)), (0.5, (0xD2, 0x1F, 0x24)), (1.0, (0x8E, 0x0B, 0x10))]
        gradient = Image.new("RGBA", (big, big))
        pixels = gradient.load()
        for y in range(big):
            for x in range(big):
                t = (x + y) / (2 * (big - 1))
                for (t0, c0), (t1, c1) in zip(stops, stops[1:]):
                    if t0 <= t <= t1:
                        f = (t - t0) / (t1 - t0)
                        pixels[x, y] = tuple(round(a + (b - a) * f) for a, b in zip(c0, c1)) + (255,)
                        break
        mask = Image.new("L", (big, big), 0)
        ImageDraw.Draw(mask).rounded_rectangle([0, 0, big - 1, big - 1], radius=20 * unit, fill=255)
        image.paste(gradient, (0, 0), mask)
        colour = (255, 255, 255, 255)
    else:
        colour = (0xD2, 0x1F, 0x24, 255)
    ImageDraw.Draw(image).polygon([map_point(p) for p in cloud()], fill=colour)
    return image.resize((size, size), Image.LANCZOS)


def main():
    os.makedirs(ASSETS, exist_ok=True)
    sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256]
    images = {s: draw(s) for s in sizes}
    images[256].save(os.path.join(ASSETS, "MegaGlass.ico"), sizes=[(s, s) for s in sizes],
                     append_images=[images[s] for s in sizes[:-1]])
    images[64].save(os.path.join(ASSETS, "AppIcon.png"))
    draw(256).save(os.path.join(ASSETS, "AppIcon-256.png"))
    print("Icons written to", ASSETS)


if __name__ == "__main__":
    sys.exit(main())
