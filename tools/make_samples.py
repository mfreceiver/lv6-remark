#!/usr/bin/env python3
"""生成 FTIF 测试输入、规范行参照与固定种子的轨迹。"""

import argparse
import hashlib
import json
from pathlib import Path
import random
import uuid
import zlib

from PIL import Image, ImageDraw, features
import PIL

SEED = 155605
DPI = (96, 96)


def sha256(data):
    return "sha256:" + hashlib.sha256(data).hexdigest()


def odd_rgba():
    image = Image.new("RGBA", (257, 131))
    draw = ImageDraw.Draw(image)
    for y in range(image.height):
        draw.line((0, y, image.width - 1, y), fill=(37, 91, 157, 255) if y % 2 else (219, 167, 69, 255))
    for corner, color in zip(((0, 0), (256, 0), (0, 130), (256, 130)), ("red", "#00ff00", "blue", "yellow")):
        draw.point(corner, fill=color)
    for x, color in ((102, (255, 0, 0, 128)), (114, (0, 0, 255, 128)),
                     (126, (17, 99, 31, 0)), (138, (128, 64, 32, 128))):
        draw.rectangle((x, 61, x + 8, 69), fill=color)
    return image


def synthetic_4k():
    width, height = 3840, 2160
    x_gradient = bytes(x * 255 // (width - 1) for x in range(width))
    rows = bytearray(width * height * 3)
    for y in range(height):
        offset = y * width * 3
        end = offset + width * 3
        rows[offset:end:3] = x_gradient
        rows[offset + 1:end:3] = bytes([y * 255 // (height - 1)]) * width
        rows[offset + 2:end:3] = bytes([110 + (y // 80) % 4 * 25]) * width
    image = Image.frombytes("RGB", (width, height), bytes(rows))
    draw = ImageDraw.Draw(image)
    for x in range(0, width, 160):
        draw.line((x, 0, x, height - 1), fill="#274254")
    for y in range(0, height, 120):
        draw.line((0, y, width - 1, y), fill="#274254")
    for x, y, color in ((240, 260, "#f7f7f7"), (1310, 680, "#405088"), (2550, 420, "#e1bc47")):
        draw.rectangle((x, y, x + 920, y + 610), fill=color, outline="#1c2432", width=5)
        draw.rectangle((x + 5, y + 5, x + 915, y + 55), fill="#31364d")
    return image


def tail_rows(height):
    image = Image.new("RGB", (13, height))
    draw = ImageDraw.Draw(image)
    for y in range(height):
        draw.line((0, y, 12, y), fill=(y * 3 % 256, (y * 9 + 12) % 256, 211))
        draw.point((12, y), fill="#ff00ff")
    draw.line((0, height - 1, 12, height - 1), fill="#ff00ff")
    return image


def normalize_rgba(image):
    if image.mode != "RGBA":
        return image
    transparent = image.getchannel("A").point([255] + [0] * 255)
    result = image.copy()
    result.paste((0, 0, 0, 0), mask=transparent)
    return result


def write_sample(directory, name, image, rows_per_strip=32, source=None):
    image_path = directory / f"{name}.png"
    image.save(image_path, dpi=DPI)
    canonical = normalize_rgba(image)
    rows = canonical.tobytes()
    (directory / f"{name}.rows").write_bytes(rows)
    width, height = canonical.size
    result = {
        "input": image_path.name,
        "rows": f"{name}.rows",
        "size": [width, height],
        "mode": canonical.mode,
        "dpi": list(DPI),
        "rowsPerStrip": rows_per_strip,
        "targetStripBytes": rows_per_strip * width * len(canonical.getbands()),
        "sha256": sha256(rows),
        "corners": [list(canonical.getpixel(point)) for point in
                    ((0, 0), (width - 1, 0), (0, height - 1), (width - 1, height - 1))],
    }
    if source:
        result["source"] = source
    return result


def annotation(kind, identifier, x, y, width, height, **style):
    return {"$type": kind, "id": str(uuid.UUID(int=identifier)),
            "startPoint": {"x": x, "y": y}, "endPoint": {"x": x + width, "y": y + height}, **style}


def mixed_annotations(groups, stacked):
    objects = []
    for i in range(groups):
        x, y = 40 + (i % 5) * 330, 45 + (i // 5) * 145
        identifier = i * 5 + 1
        objects.extend([
            annotation("Text", identifier, x, y, 150, 65, text=f"核对第{i + 1}处", fontFamily="SimHei",
                       fontSize=48, isBold=True, horizontalAlignment="center", textColor="#EF4444",
                       backgroundColor="#FFFFFF", backgroundPadding=8, backgroundBorder=True,
                       backgroundBorderWidth=2, strokeColor="#EF4444", strokeWidth=0),
            annotation("Blur", identifier + 1, x + 40, y + 20, 45, 50, amount=10),
            annotation("Pixelate", identifier + 2, x + 55, y + 30, 45, 50, amount=10),
            annotation("Freehand", identifier + 3, x, y + 76, 80, 19, strokeColor="#EF4444",
                       strokeWidth=4, points=[{"x": x + dx, "y": y + dy}
                                              for dx, dy in ((0, 76), (25, 82), (60, 76), (80, 95))]),
            annotation("Number", identifier + 4, x + 160, y, 42, 42, number=i + 1, stepType="numeric",
                       fontSize=30, isBold=True, textColor="#FFFFFF", fillColor="#EF4444",
                       strokeColor="#00000000"),
        ])
    if stacked:
        objects.append({**objects[0], "id": str(uuid.UUID(int=1001))})
        for i in (2, 3):
            objects.append(annotation("Number", 1000 + i, 105 + i * 24, 98, 36, 24,
                                      number=i, fontSize=30, fillColor="#EF4444"))
    return objects


def write_trace(directory, name, canvas, image_name, paths=0, groups=0, stacked=False):
    width, height = canvas
    rng = random.Random(SEED)
    objects = []
    for _ in range(paths):
        id_value = str(uuid.UUID(int=rng.getrandbits(128), version=4))
        points = [{"x": round(rng.uniform(1, width - 2), 5), "y": round(rng.uniform(1, height - 2), 5)}
                  for _ in range(180)]
        objects.append({"$type": "Freehand", "id": id_value, "points": points, "startPoint": points[0],
                        "endPoint": points[-1], "strokeColor": "#EF4444", "strokeWidth": 4})
    objects.extend(mixed_annotations(groups, stacked))
    trace = {
        "version": 1,
        "app": "lv6-remark 1.0.0",
        "createdAt": "2026-12-03T10:00:00+08:00",
        "modifiedAt": "2026-12-03T10:05:00+08:00",
        "source": {"fileName": image_name, "pixelFormat": "B8G8R8A8"},
        "canvas": {"width": width, "height": height},
        "annotations": objects,
    }
    raw = json.dumps(trace, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
    compressor = zlib.compressobj(level=6, wbits=-zlib.MAX_WBITS)
    payload = compressor.compress(raw) + compressor.flush()
    if paths and not (65_536 < len(payload) <= 17 << 20 and len(raw) <= 16 << 20):
        raise ValueError(f"{name} 的压缩轨迹大小未达到测试门槛：{len(payload)}")
    (directory / f"{name}.trace.json").write_bytes(raw)
    (directory / f"{name}.trace.deflate").write_bytes(payload)
    return {"file": f"{name}.trace.json", "annotations": len(objects), "bytes": len(raw),
            "deflateBytes": len(payload), "sha256": sha256(raw)}


def write_import_samples(directory, rgba):
    fixtures = {
        "gray8.tif": rgba.convert("L"),
        "palette8.tif": rgba.convert("P", palette=Image.Palette.ADAPTIVE),
        "rgb.tif": rgba.convert("RGB"),
        "rgba.tif": rgba,
        "gray16.tif": Image.frombytes("I;16", (3, 2), b"\x01\x80" * 6),
        "plain.bmp": rgba.convert("RGB"),
    }
    for name, image in fixtures.items():
        image.save(directory / name)

    first = rgba.convert("RGB")
    second = Image.new("RGB", first.size, "green")
    first.save(directory / "multiple.tif", save_all=True, append_images=[second])
    exif = first.getexif()
    exif[274] = 6
    first.save(directory / "orientation.jpg", quality=100, subsampling=0, exif=exif)
    first.save(directory / "orientation.tif", tiffinfo={274: 6})


def padded_bgra(directory, image):
    output = bytearray()
    rgba = image.tobytes()
    stride = image.width * 4
    for start in range(0, len(rgba), stride):
        row = rgba[start:start + stride]
        for r, g, b, a in zip(row[::4], row[1::4], row[2::4], row[3::4]):
            output.extend(((b * a + 127) // 255, (g * a + 127) // 255, (r * a + 127) // 255, a))
        output.extend(b"\xA5" * 12)
    path = directory / "F-A.bgra-premul"
    path.write_bytes(output)
    return {"path": path.name, "rowBytes": stride + 12, "padding": "a5", "sha256": sha256(output)}


def generate(directory, real_4k):
    directory.mkdir(parents=True, exist_ok=True)
    rgba = odd_rgba()
    generated = synthetic_4k()
    samples = {
        "F-A": write_sample(directory, "F-A", rgba),
        "F-B": write_sample(directory, "F-B", generated, source="synthetic"),
        "F-C": write_sample(directory, "F-C", tail_rows(65)),
        "F-C64": write_sample(directory, "F-C64", tail_rows(64)),
        "F-D": write_sample(directory, "F-D", rgba),
    }
    samples["F-A"]["premultipliedReference"] = padded_bgra(directory, rgba)
    samples["F-A"]["trace"] = write_trace(directory, "F-A-empty", rgba.size, "F-A.png")
    samples["F-B"]["trace"] = write_trace(directory, "F-B-100", generated.size, "F-B.png", groups=20)
    samples["F-D"]["trace"] = write_trace(directory, "F-D", rgba.size, "F-D.png", paths=42)
    samples["F-D"]["stackedTrace"] = write_trace(directory, "F-D-stacked", rgba.size, "F-D.png",
                                                groups=1, stacked=True)

    if real_4k:
        with Image.open(real_4k) as screenshot:
            if screenshot.size != (3840, 2160) or screenshot.convert("RGBA").getchannel("A").getextrema() != (255, 255):
                raise ValueError("真实截图必须是 3840×2160 且完全不透明")
            screenshot = screenshot.convert("RGB")
        samples["F-B-real"] = write_sample(directory, "F-B-real", screenshot, source=real_4k.name)
        samples["F-B-real"]["inputFileSha256"] = sha256(real_4k.read_bytes())
        samples["F-B-real"]["trace"] = write_trace(directory, "F-B-real-100", screenshot.size,
                                                   "F-B-real.png", groups=20)
        joint = Image.new("RGBA", (3841, 2161), (128, 64, 32, 128))
        joint.paste(screenshot, (0, 0))
        samples["F-D2"] = write_sample(directory, "F-D2", joint, source="F-B-real")
        samples["F-D2"]["trace"] = write_trace(directory, "F-D2", joint.size, "F-D2.png", paths=42)

    imports = directory / "F-E"
    imports.mkdir(exist_ok=True)
    write_import_samples(imports, rgba)
    manifest = {"seed": SEED, "pillow": PIL.__version__, "libtiff": features.version("libtiff"), "samples": samples}
    manifest_path = directory / "manifest.json"
    manifest_path.write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(manifest_path)
    for name, sample in samples.items():
        width, height = sample["size"]
        print(f"{name}: {width}×{height} {sample['mode']} {sample['sha256']}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--out", type=Path, default=Path("artifacts/fixtures"))
    parser.add_argument("--real-4k", type=Path, help="脱敏且不透明的真实 3840×2160 截图")
    args = parser.parse_args()
    generate(args.out, args.real_4k)


if __name__ == "__main__":
    main()
