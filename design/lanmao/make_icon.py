"""Build the Lanmao brand icon from the supplied reference portrait.

The blue cat illustration is kept as painted; only the irises are re-toned to a
high-contrast golden yellow. The square portrait is then masked into a rounded
app-icon tile and exported at every size used by the dashboard and favicon.
"""

from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw, ImageFilter

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent.parent
EXPORTS = HERE / "exports"
MASTER_DIR = HERE / "master"
REFERENCE = HERE / "reference-cat.png"
PUBLIC = ROOT / "server" / "public"

MASTER = 1024
TILE_RADIUS = 232  # 22.7% at 1024 — same squircle proportion as the app icon language
EXPORT_SIZES = [16, 24, 32, 38, 44, 48, 64, 128, 180, 192, 256, 310, 512]

# Iris ellipses measured on the 310×310 reference; scaled to the master canvas.
EYES_310 = [(112.0, 172.0, 23.5, 16.3), (197.0, 169.5, 24.0, 17.2)]
REF_SIZE = 310.0


def smoothstep(edge0, edge1, values):
    t = np.clip((values - edge0) / (edge1 - edge0), 0.0, 1.0)
    return t * t * (3.0 - 2.0 * t)


def recolor_irises(rgb):
    """Shift the bright cyan irises to golden yellow while keeping pupil and catchlights."""
    scale = rgb.width / REF_SIZE
    hsv = np.asarray(rgb.convert("HSV")).astype(np.float32)
    h, s, v = hsv[..., 0], hsv[..., 1], hsv[..., 2]

    yy, xx = np.mgrid[0 : rgb.height, 0 : rgb.width].astype(np.float32)
    ellipse = np.zeros((rgb.height, rgb.width), dtype=np.float32)
    for cx, cy, rx, ry in EYES_310:
        cx, cy, rx, ry = cx * scale, cy * scale, rx * scale, ry * scale
        d = np.sqrt(((xx - cx) / rx) ** 2 + ((yy - cy) / ry) ** 2)
        ellipse = np.maximum(ellipse, np.clip((1.0 - d) / (2.0 * scale / min(rx, ry)), 0.0, 1.0))

    # Gate: keep the near-black pupil, dark eyelid rim and white catchlight untouched.
    color_gate = smoothstep(70.0, 112.0, v) * smoothstep(45.0, 85.0, s)
    mask = ellipse * color_gate

    # Hue 31/255 ≈ 44°, S≈0.88–0.94, slightly brighter V: golden yellow with punch.
    new_h = 31.0 + (h - 190.0) * 0.04
    new_s = np.clip(s * 0.88 + 20.0, 0.0, 255.0)
    new_v = np.clip(v * 1.1 + 10.0, 0.0, 255.0)
    new_hsv = np.stack([new_h, new_s, new_v], axis=-1)
    recolored = Image.fromarray(np.clip(new_hsv, 0, 255).astype(np.uint8), "HSV").convert("RGB")
    recolored_arr = np.asarray(recolored).astype(np.float32)
    base_arr = np.asarray(rgb).astype(np.float32)
    blended = base_arr * (1.0 - mask[..., None]) + recolored_arr * mask[..., None]
    return Image.fromarray(np.clip(blended, 0, 255).astype(np.uint8), "RGB")


def rounded_mask(size, radius, inset=0, supersample=4):
    canvas = size * supersample
    mask = Image.new("L", (canvas, canvas), 0)
    draw = ImageDraw.Draw(mask)
    r = radius * supersample
    i = inset * supersample
    draw.rounded_rectangle((i, i, canvas - 1 - i, canvas - 1 - i), radius=r, fill=255)
    return mask.resize((size, size), Image.LANCZOS)


def build_master():
    source = Image.open(REFERENCE).convert("RGB")
    up = source.resize((MASTER, MASTER), Image.LANCZOS)
    up = up.filter(ImageFilter.UnsharpMask(radius=2.2, percent=70, threshold=2))
    art = recolor_irises(up)
    art.save(MASTER_DIR / "lanmao-art-square.png", optimize=True)

    tiled = art.convert("RGBA")
    # A hairline inner light rim gives the tile a crisp edge on both dark and light shells.
    overlay_big = Image.new("RGBA", (MASTER * 4, MASTER * 4), (0, 0, 0, 0))
    od = ImageDraw.Draw(overlay_big)
    inset = 4 * 4
    od.rounded_rectangle(
        (inset, inset, MASTER * 4 - 1 - inset, MASTER * 4 - 1 - inset),
        radius=(TILE_RADIUS - 4) * 4,
        outline=(214, 243, 255, 74),
        width=4 * 4,
    )
    overlay = overlay_big.resize((MASTER, MASTER), Image.LANCZOS)
    tiled = Image.alpha_composite(tiled, overlay)
    tiled.putalpha(rounded_mask(MASTER, TILE_RADIUS))
    tiled.save(MASTER_DIR / "lanmao-icon-master.png", optimize=True)
    return art, tiled


def export_all(art, tiled):
    EXPORTS.mkdir(parents=True, exist_ok=True)
    MASTER_DIR.mkdir(parents=True, exist_ok=True)
    for size in EXPORT_SIZES:
        icon = tiled.resize((size, size), Image.LANCZOS)
        icon.save(EXPORTS / f"lanmao-icon-{size}.png", optimize=True)

    # Opaque, full-bleed square for iOS (the OS applies its own corner mask).
    touch = art.resize((180, 180), Image.LANCZOS)
    touch.save(EXPORTS / "apple-touch-icon.png", optimize=True)

    # Multi-size favicon.
    base = Image.open(EXPORTS / "lanmao-icon-48.png").convert("RGBA")
    ico_images = [
        Image.open(EXPORTS / f"lanmao-icon-{s}.png").convert("RGBA") for s in (48, 32, 16)
    ]
    base.save(EXPORTS / "favicon.ico", format="ICO", sizes=[(16, 16), (32, 32), (48, 48)], append_images=ico_images[1:])
    print(f"Exported {len(EXPORT_SIZES)} icon sizes + favicon.ico + apple-touch-icon.png")


if __name__ == "__main__":
    EXPORTS.mkdir(parents=True, exist_ok=True)
    MASTER_DIR.mkdir(parents=True, exist_ok=True)
    square_art, icon_master = build_master()
    export_all(square_art, icon_master)
