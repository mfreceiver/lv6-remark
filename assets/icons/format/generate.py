"""Generate grid-aligned format badges, renders, and inspection sheet."""
import re
import shutil
import subprocess
import tempfile
from pathlib import Path
from xml.etree import ElementTree as ET

from PIL import Image, ImageDraw

ROOT = Path(__file__).resolve().parent
SIZES = (16, 20, 24, 32, 48, 64, 256)
COLORS = {'ftif': ('#DC2626', '#FFFFFF'), 'tif': ('#7C3AED', '#FFFFFF'),
          'png': ('#2563EB', '#FFFFFF'), 'jpg': ('#F5A524', '#2A1A00'),
          'bmp': ('#5B6472', '#FFFFFF')}
BADGE = 'M27 8H101Q120 8 120 27V101Q120 120 101 120H27Q8 120 8 101V27Q8 8 27 8Z'
# Each filled square is one 8 x 8 unit cell. Rows 0..7 map to y=32..96.
GLYPHS = {
    'F': ('111','100','100','111','100','100','100','100'),
    'T': ('111','010','010','010','010','010','010','010'),
    'i': ('1','1','1','1','1','1','1','1'),
    'I': ('111','010','010','010','010','010','010','111'),
    'P': ('111','101','101','111','100','100','100','100'),
    'N': ('1001','1101','1101','1011','1011','1001','1001','1001'),
    'G': ('111','100','100','100','111','101','101','111'),
    'J': ('111','001','001','001','001','101','101','111'),
    'B': ('111','101','101','111','101','101','101','111'),
    'M': ('1001','1111','1101','1001','1001','1001','1001','1001'),
}
WORDS = {'ftif': 'FTiF', 'tif': 'TiF', 'png': 'PNG', 'jpg': 'JPG', 'bmp': 'BMP'}
# The letter block starts on a whole cell so that no edge falls between pixels at 16 px.
STARTS = {'ftif': 16, 'tif': 24, 'png': 16, 'jpg': 16, 'bmp': 16}


def write_svg(name):
    bg, fg = COLORS[name]
    glyphs = [GLYPHS[c] for c in WORDS[name]]
    widths = [len(g[0]) for g in glyphs]
    gaps = [1] * (len(widths) - 1)
    if name == 'ftif':
        gaps[1] = 0
    block = sum(widths) + sum(gaps)
    assert block <= 12
    x = STARTS[name]
    cells = []
    for index, (glyph, width) in enumerate(zip(glyphs, widths)):
        assert len(glyph) == 8 and all(len(row) == width for row in glyph)
        for y, row in enumerate(glyph, 4):
            for dx, pixel in enumerate(row):
                if pixel == '1':
                    cells.append(f'M{x + dx*8} {y*8}h8v8h-8z')
        x += width * 8
        if index < len(gaps):
            x += gaps[index] * 8
    letters = ' '.join(cells)
    svg = (f'<svg xmlns="http://www.w3.org/2000/svg" width="1024" height="1024" viewBox="0 0 128 128">\n'
           f'  <path fill="{bg}" d="{BADGE}"/>\n'
           f'  <path fill="{fg}" d="{letters}"/>\n</svg>\n')
    (ROOT / f'{name}.svg').write_text(svg)
    # All drawing primitives are exactly one grid cell, including their edges.
    commands = re.findall(r'M(\d+) (\d+)h(\d+)v(\d+)h(-\d+)z', letters)
    assert len(commands) == len(cells)
    assert all((int(x) - STARTS[name]) % 8 == 0 and int(y) % 8 == 0
               and 16 <= int(x) < 112 and 32 <= int(y) < 96
               and (w, h, back) == ('8', '8', '-8')
               for x, y, w, h, back in commands)
    root = ET.fromstring(svg)
    paths = list(root)
    assert len(paths) == 2 and [p.attrib['fill'] for p in paths] == [bg, fg]
    assert all(p.tag.endswith('path') and set(p.attrib) == {'fill', 'd'} for p in paths)


def main():
    if not shutil.which('gdk-pixbuf-thumbnailer'):
        raise SystemExit('Install gdk-pixbuf-thumbnailer with SVG support.')
    output, preview = ROOT / 'render', ROOT / 'preview'
    output.mkdir(exist_ok=True)
    preview.mkdir(exist_ok=True)
    # Two sizes on two backgrounds, with the actual 16/24 px images enlarged 8x.
    sheet = Image.new('RGB', (5 * 218, 4 * 226))
    draw = ImageDraw.Draw(sheet)
    with tempfile.TemporaryDirectory(dir=ROOT) as temporary:
        for column, name in enumerate(COLORS):
            write_svg(name)
            source = Path(temporary) / f'{name}.png'
            subprocess.run(['gdk-pixbuf-thumbnailer', '-s', '1024', str(ROOT / f'{name}.svg'), str(source)], check=True)
            with Image.open(source) as image:
                master = image.convert('RGBA')
            assert master.size == (1024, 1024)
            frames = {size: master.resize((size, size), Image.Resampling.BOX) for size in SIZES}
            for size, frame in frames.items():
                frame.save(output / f'{name}-{size}.png')
            # Interior pixels prove both flat colors survive rasterization unchanged.
            bg, fg = COLORS[name]
            for color, point in ((bg, (64 * 8, 20 * 8)), (fg, (STARTS[name] * 8 + 4, 32 * 8 + 4))):
                assert master.getpixel(point) == (*bytes.fromhex(color[1:]), 255), (name, color)
            for row, (size, background) in enumerate(( (16, '#FFFFFF'), (16, '#222327'), (24, '#FFFFFF'), (24, '#222327') )):
                x, y = column * 218, row * 226
                draw.rectangle((x, y, x + 217, y + 225), fill=background)
                draw.text((x + 8, y + 6), f'{name.upper()}  {size}px x8', fill='#222327' if background == '#FFFFFF' else '#FFFFFF')
                enlarged = frames[size].resize((size * 8, size * 8), Image.Resampling.NEAREST)
                sheet.paste(enlarged, (x + (218 - size * 8) // 2, y + 27), enlarged)
    sheet.save(preview / 'sheet.png')
    print('Verified grid cell coordinates, 8-unit cell thickness, SVG paths and colors.')
    print(f'Rendered {len(COLORS) * len(SIZES)} PNGs and inspection sheet.')


if __name__ == '__main__':
    main()
