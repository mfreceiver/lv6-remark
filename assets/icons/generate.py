"""Render the SVG masters, assemble Windows icons, and verify every frame."""

import shutil
import subprocess
from pathlib import Path

from PIL import Image

ROOT = Path(__file__).resolve().parent
REPO = ROOT.parent.parent
APP_ASSETS = REPO / "src" / "Lv6.Remark.App" / "Assets"
ICONS = ("app-icon", "file-ftif", "file-mtif")
SIZES = (16, 20, 24, 32, 40, 48, 64, 128, 256)
BACKGROUNDS = {"light": "#FFFFFF", "dark": "#222327", "accent": "#3E83F2"}
GAP = 12


def render_svg(source, png, size):
    if shutil.which("rsvg-convert"):
        command = ["rsvg-convert", "-w", str(size), "-h", str(size), "-o", str(png), str(source)]
    elif shutil.which("gdk-pixbuf-thumbnailer"):
        command = ["gdk-pixbuf-thumbnailer", "-s", str(size), str(source), str(png)]
    else:
        raise SystemExit("Install rsvg-convert or gdk-pixbuf-thumbnailer with SVG support.")
    subprocess.run(command, check=True)
    return png


def render(name, size=1024):
    source = ROOT / f"{name}.svg"
    png = ROOT / f"{name}-{size}.png" if name in ICONS else ROOT / f"{name}.png"
    render_svg(source, png, size)
    return png


def build_icon(name):
    ico = ROOT / f"{name}.ico"
    expected_sizes = {(size, size) for size in SIZES}

    with Image.open(render(name)) as rendered:
        master = rendered.convert("RGBA")
    if master.size != (1024, 1024):
        raise ValueError(f"{name}: expected a 1024 × 1024 master")
    master.save(ico, sizes=sorted(expected_sizes))

    with Image.open(ico) as icon:
        if icon.ico.sizes() != expected_sizes:
            raise ValueError(f"{ico}: unexpected ICO sizes {icon.ico.sizes()}")
        frames = {size: icon.ico.getimage((size, size)).convert("RGBA") for size in SIZES}
        for size, frame in frames.items():
            low, high = frame.getchannel("A").getextrema()
            if low != 0 or high != 255:
                raise ValueError(f"{ico}: {size}px frame lacks transparent or opaque pixels")
        return master, frames


def write_neutral_assets(app_master):
    APP_ASSETS.mkdir(exist_ok=True)
    app_master.resize((256, 256), Image.Resampling.LANCZOS).save(APP_ASSETS / "app-icon-256.png", optimize=True)
    shutil.copyfile(ROOT / "app-icon.ico", APP_ASSETS / "app-icon.ico")
    watermark = render_svg(ROOT / "watermark.svg", APP_ASSETS / "browser-watermark.png", 320)
    with Image.open(watermark) as image:
        if image.size != (320, 320) or image.mode != "RGBA":
            raise ValueError("watermark: expected a 320 × 320 RGBA PNG")


def write_previews(icons, preview):
    small_sizes = SIZES[:-1]
    largest = SIZES[-1]
    row_height = small_sizes[-1]
    row_width = sum(small_sizes) + (len(small_sizes) - 1) * GAP
    width = len(icons) * (largest + GAP) + GAP
    bottom = GAP + len(icons) * (row_height + GAP)
    height = bottom + largest + GAP
    for theme, background in BACKGROUNDS.items():
        panel = Image.new("RGBA", (width, height), background)
        for index, (_, frames) in enumerate(icons):
            x = (width - row_width) // 2
            y = GAP + index * (row_height + GAP)
            for size in small_sizes:
                panel.alpha_composite(frames[size], (x, y + (row_height - size) // 2))
                x += size + GAP
            panel.alpha_composite(frames[largest], (GAP + index * (largest + GAP), bottom))
        panel.convert("RGB").save(preview / f"{theme}.png")

    for size in (SIZES[0], largest):
        tile_width = len(icons) * (size + GAP) + GAP
        tile_height = size + 2 * GAP
        strip = Image.new("RGB", (tile_width * len(BACKGROUNDS), tile_height))
        for column, background in enumerate(BACKGROUNDS.values()):
            tile = Image.new("RGBA", (tile_width, tile_height), background)
            for index, (_, frames) in enumerate(icons):
                tile.alpha_composite(frames[size], (GAP + index * (size + GAP), GAP))
            strip.paste(tile.convert("RGB"), (column * tile_width, 0))
        strip.save(preview / f"{size}px.png")


def main():
    icons = [build_icon(name) for name in ICONS]
    write_neutral_assets(icons[0][0])
    preview = ROOT / "preview"
    preview.mkdir(exist_ok=True)
    write_previews(icons, preview)
    print(f"Verified {len(icons)} icons with {len(SIZES)} ICO frames each, plus neutral app assets and watermark.")


if __name__ == "__main__":
    main()
