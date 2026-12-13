"""Draws Assets/writewatch.ico: a drive with a down arrow (data being written) on a blue tile.

Run from the repo root to remake the icon: python src/WriteWatch/Assets/make_icon.py
The tray's alert icon is this icon with a red dot added at run time (AppIcons.cs).
"""
from pathlib import Path
from PIL import Image, ImageDraw

OUT = Path(__file__).resolve().parent / "writewatch.ico"
BLUE, WHITE, LIGHT = (31, 78, 121, 255), (255, 255, 255, 255), (120, 200, 255, 255)


def draw(size: int) -> Image.Image:
    s = 4  # draw large and shrink, for smooth edges
    n = size * s
    img = Image.new("RGBA", (n, n), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    d.rounded_rectangle([0, 0, n - 1, n - 1], radius=n * 0.2, fill=BLUE)
    # The drive: a rounded bar near the bottom with a status light.
    d.rounded_rectangle([n * 0.16, n * 0.62, n * 0.84, n * 0.84], radius=n * 0.06, fill=WHITE)
    r = n * 0.035
    d.ellipse([n * 0.70 - r, n * 0.73 - r, n * 0.70 + r, n * 0.73 + r], fill=BLUE)
    # The arrow: a shaft and a head pointing down into the drive.
    d.rectangle([n * 0.43, n * 0.12, n * 0.57, n * 0.36], fill=LIGHT)
    d.polygon([(n * 0.26, n * 0.33), (n * 0.74, n * 0.33), (n * 0.50, n * 0.55)], fill=LIGHT)
    return img.resize((size, size), Image.LANCZOS)


if __name__ == "__main__":
    sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256]
    big = draw(256)
    big.save(OUT, format="ICO", sizes=[(x, x) for x in sizes], append_images=[draw(x) for x in sizes])
    print(f"Wrote {OUT}")
