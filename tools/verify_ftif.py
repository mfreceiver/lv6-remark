#!/usr/bin/env python3
"""独立解析经典 TIFF 目录，并用 Pillow 解码 FTIF 或标准 TIFF。"""

import argparse
import hashlib
import json
from pathlib import Path
import struct
import sys
import zlib

from PIL import Image, features
import PIL

TYPE_WIDTH = {1: 1, 2: 1, 3: 2, 4: 4, 5: 8, 6: 1, 7: 1, 8: 2,
              9: 4, 10: 8, 11: 4, 12: 8, 13: 4}
BASE_TAGS = {256, 257, 258, 259, 262, 273, 274, 277, 278, 279, 282, 283, 284, 296, 317}
PRIVATE_TAGS = {65000, 65001, 65002, 65003, 65004}
MAX_PIXELS = 100_000_000
MAX_STRIP = 64 << 20
MAX_TRACE = 16 << 20


def require(condition, message):
    if not condition:
        raise ValueError(message)


def sha256(data):
    return "sha256:" + hashlib.sha256(data).hexdigest()


class ClassicTiff:
    def __init__(self, path, stream):
        self.path = path
        self.stream = stream
        self.size = path.stat().st_size
        self.ranges = [(0, 8)]
        require(8 <= self.size <= 0xFFFFFFFF, "文件大小超出经典 TIFF 范围")
        header, self.first_offset = struct.unpack("<4sI", self.read(0, 8))
        require(header == b"II*\x00", "文件头应为小端经典 TIFF")

    def read(self, offset, size):
        require(0 <= offset <= self.size and 0 <= size <= self.size - offset,
                f"文件范围越界（偏移 {offset}，长度 {size}）")
        self.stream.seek(offset)
        data = self.stream.read(size)
        require(len(data) == size, f"无法读取偏移 {offset} 的 {size} 字节")
        return data

    def track(self, offset, size):
        require(offset >= 8 and size > 0 and offset + size <= self.size,
                f"TIFF 数据块范围无效（偏移 {offset}，长度 {size}）")
        self.ranges.append((offset, offset + size))

    def directory(self, offset):
        require(offset >= 8, f"无效的 IFD 偏移 {offset}")
        count, = struct.unpack("<H", self.read(offset, 2))
        require(0 < count <= 256, f"IFD {offset} 标签数量无效：{count}")
        self.track(offset, 2 + count * 12 + 4)
        raw = self.read(offset + 2, count * 12 + 4)
        next_offset, = struct.unpack_from("<I", raw, count * 12)
        require(next_offset == 0, f"IFD {offset} 的 next 应为 0，实得 {next_offset}")
        tags = {}
        for tag, type_id, count, value in struct.iter_unpack("<HHI4s", raw[:-4]):
            require(tag not in tags and type_id in TYPE_WIDTH and count > 0,
                    f"IFD {offset} 的标签 {tag} 重复或类型/计数无效")
            length = TYPE_WIDTH[type_id] * count
            if length > 4:
                position, = struct.unpack("<I", value)
                self.track(position, length)
            tags[tag] = (type_id, count, value)
        return tags

    def tag(self, tags, tag, types, count=None, maximum=1 << 20):
        require(tag in tags, f"缺少标签 {tag}")
        type_id, actual_count, value = tags[tag]
        require(type_id in types and (count is None or actual_count == count) and actual_count <= maximum,
                f"标签 {tag} 类型/计数应为 {types}/{count}，实得 {type_id}/{actual_count}")
        size = TYPE_WIDTH[type_id] * actual_count
        data = value[:size] if size <= 4 else self.read(struct.unpack("<I", value)[0], size)
        if type_id in (2, 7):
            return data
        code = {3: "H", 4: "I", 5: "I", 13: "I"}[type_id]
        return struct.unpack("<" + code * (actual_count * (2 if type_id == 5 else 1)), data)

    def verify_ranges(self, clean):
        previous_end = 0
        for start, end in sorted(self.ranges):
            require(start >= previous_end, f"TIFF 数据块在偏移 {start} 重叠")
            previous_end = end
        if clean:
            tail_length = self.size - previous_end
            require(tail_length == 0 or (tail_length == 1 and previous_end % 2
                                         and self.read(previous_end, 1) == b"\x00"),
                    f"标准 TIFF 尾部有 {tail_length} 字节未引用数据")


class DirectoryView:
    """只替换读取结果中的首 IFD 指针，让 Pillow 的 libtiff 后端读取子图。"""

    def __init__(self, stream, offset):
        self.stream = stream
        self.pointer = struct.pack("<I", offset)

    def seek(self, offset, whence=0):
        return self.stream.seek(offset, whence)

    def tell(self):
        return self.stream.tell()

    def read(self, size=-1):
        start = self.tell()
        data = self.stream.read(size)
        left = max(start, 4)
        right = min(start + len(data), 8)
        if left < right:
            return data[:left - start] + self.pointer[left - 4:right - 4] + data[right - start:]
        return data


def image_tags(tiff, tags, label):
    def one(tag, types=(3,)):
        return tiff.tag(tags, tag, types, count=1)[0]

    for tag, value in {259: 5, 262: 2, 274: 1, 284: 1, 296: 2, 317: 2}.items():
        require(one(tag) == value, f"{label} 标签 {tag} 应为 {value}")

    width, height = (one(tag, (3, 4)) for tag in (256, 257))
    require(width > 0 and height > 0 and width * height <= MAX_PIXELS, f"{label} 尺寸无效")
    channels = one(277)
    require(channels in (3, 4), f"{label} 的 SamplesPerPixel 必须为 3 或 4")
    require(tiff.tag(tags, 258, (3,), count=channels) == (8,) * channels, f"{label} 只接受 8 位样本")
    if channels == 4:
        require(one(338) == 2, f"{label} 的 ExtraSamples 必须为 2（非预乘 alpha）")
    else:
        require(338 not in tags, f"{label} 的 RGB 目录不可含 ExtraSamples")

    dpi = []
    for tag in (282, 283):
        numerator, denominator = tiff.tag(tags, tag, (5,), count=1)
        require(numerator > 0 and denominator > 0, f"{label} 的 DPI 无效")
        dpi.append(numerator / denominator)

    rows = one(278, (3, 4))
    require(rows > 0 and width * min(height, rows) * channels <= MAX_STRIP, f"{label} 的条带行数无效")
    strip_count = (height + rows - 1) // rows
    offsets = tiff.tag(tags, 273, (3, 4), count=strip_count)
    lengths = tiff.tag(tags, 279, (3, 4), count=strip_count)
    for offset, length in zip(offsets, lengths):
        require(length <= MAX_STRIP, f"{label} 的压缩条带过大")
        tiff.track(offset, length)

    return {"size": [width, height], "mode": "RGBA" if channels == 4 else "RGB", "dpi": dpi,
            "rowsPerStrip": rows, "stripCount": strip_count,
            "tailRows": height - rows * (strip_count - 1)}


def decode_image(path, offset, label, expected):
    with path.open("rb") as stream, Image.open(DirectoryView(stream, offset), formats=["TIFF"]) as image:
        require(image.mode == expected["mode"] and list(image.size) == expected["size"],
                f"{label} 的 Pillow 像素尺寸或模式与目录不符")
        image.load()
        width, height = image.size
        rows = image.tobytes()
        if image.mode == "RGBA":
            transparent = image.getchannel("A").point([255] + [0] * 255)
            if transparent.getbbox():
                for channel in "RGB":
                    hidden = Image.composite(image.getchannel(channel), Image.new("L", image.size), transparent)
                    require(hidden.getbbox() is None, f"{label} 的全透明像素含隐藏 RGB")
        corners = [list(image.getpixel(point)) for point in
                   ((0, 0), (width - 1, 0), (0, height - 1), (width - 1, height - 1))]
        return {**expected, "offset": offset, "sha256": sha256(rows), "corners": corners}


def ascii_tag(tiff, tags, tag, maximum=256):
    data = tiff.tag(tags, tag, (2,), maximum=maximum)
    require(data.endswith(b"\x00") and b"\x00" not in data[:-1], f"标签 {tag} 的 ASCII 值未正确结束")
    return data[:-1].decode("ascii")


def private_tags(tiff, tags):
    require(ascii_tag(tiff, tags, 65000) == "LV6-REMARK", "65000 签名无效")
    require(tiff.tag(tags, 65001, (3,), count=1) == (1,), "65001 格式版本应为 1")
    app_version = ascii_tag(tiff, tags, 65004)
    require(bool(app_version), "65004 程序版本为空")

    payload = tiff.tag(tags, 65002, (7,), maximum=17 << 20)
    decoder = zlib.decompressobj(wbits=-zlib.MAX_WBITS)
    trace = decoder.decompress(payload, MAX_TRACE + 1)
    require(decoder.eof and not decoder.unused_data and len(trace) <= MAX_TRACE,
            "65002 不是完整、单一且在大小上限内的原始 Deflate 载荷")
    trace_object = json.loads(trace.decode("utf-8"))
    require(isinstance(trace_object, dict) and trace_object.get("version") == 1
            and isinstance(trace_object.get("annotations"), list) and len(trace_object["annotations"]) <= 5000,
            "65002 的轨迹版本或标注数组无效")

    manifest = json.loads(ascii_tag(tiff, tags, 65003, maximum=64 << 10))
    require(isinstance(manifest, dict) and set(manifest) == {"v", "canvas", "base", "trace", "composite"}
            and manifest["v"] == 1, "65003 清单的字段或版本无效")
    return {"appVersion": app_version, "traceSha256": sha256(trace), "traceBytes": len(trace),
            "traceDeflateBytes": len(payload), "annotations": len(trace_object["annotations"]),
            "manifest": manifest}, trace_object.get("canvas")


def verify(path, clean):
    require(features.check("libtiff"), "Pillow 未启用 libtiff")
    Image.MAX_IMAGE_PIXELS = MAX_PIXELS

    with path.open("rb") as stream:
        tiff = ClassicTiff(path, stream)
        first = tiff.first_offset
        tags = tiff.directory(first)
        root = image_tags(tiff, tags, "IFD0")
        images = {"composite": (first, root)}
        metadata = {}
        expected_tags = BASE_TAGS | ({338} if root["mode"] == "RGBA" else set())

        if clean:
            require(set(tags) == expected_tags, f"标准 TIFF 标签集合不符：{sorted(set(tags) ^ expected_tags)}")
        else:
            require(set(tags) == expected_tags | PRIVATE_TAGS | {330}, "IFD0 标准/私有标签集合不符")
            base_offset, thumb_offset = tiff.tag(tags, 330, (4, 13), count=2)
            require(len({first, base_offset, thumb_offset}) == 3, "两个 SubIFD 偏移必须互异且不指回 IFD0")
            for label, offset in (("base", base_offset), ("thumbnail", thumb_offset)):
                child_tags = tiff.directory(offset)
                child = image_tags(tiff, child_tags, label)
                allowed = BASE_TAGS | ({338} if child["mode"] == "RGBA" else set())
                # 254 可指示缩小分辨率副本。
                if 254 in child_tags:
                    tiff.tag(child_tags, 254, (4,), count=1)
                    allowed.add(254)
                require(set(child_tags) == allowed, f"{label} 子目录标签集合不符")
                images[label] = offset, child

            base = images["base"][1]
            thumb = images["thumbnail"][1]
            require(all(base[k] == root[k] for k in ("size", "mode", "dpi")), "底图与主图的尺寸、通道或 DPI 不符")
            longest = min(256, max(root["size"]))
            scale = longest / max(root["size"])
            require(thumb["mode"] == "RGB" and max(thumb["size"]) == longest
                    and all(abs(actual - max(1, source * scale)) < 1
                            for actual, source in zip(thumb["size"], root["size"])), "缩略图的尺寸比例或通道无效")

            metadata, trace_canvas = private_tags(tiff, tags)
            width, height = root["size"]
            require(trace_canvas == {"width": width, "height": height}
                    and metadata["manifest"]["canvas"] == [width, height], "轨迹、清单与 IFD0 画布不一致")
            require(metadata["manifest"]["trace"] == metadata["traceSha256"], "解压所得轨迹与清单哈希不符")

        tiff.verify_ranges(clean)
        decoded = {label: decode_image(path, offset, label, expected)
                   for label, (offset, expected) in images.items()}
        if not clean:
            for label in ("composite", "base"):
                require(decoded[label]["sha256"] == metadata["manifest"][label], f"{label} 规范行哈希与清单不符")

        stream.seek(0)
        return {"file": str(path), "sha256": "sha256:" + hashlib.file_digest(stream, "sha256").hexdigest(),
                "pillow": PIL.__version__, "libtiff": features.version("libtiff"),
                "images": decoded, **metadata}


def check_reference(report, path, sample, clean, expect_trace):
    reference = json.loads(path.read_text(encoding="utf-8"))["samples"][sample]
    actual = report["images"]["composite" if clean else "base"]
    for field in ("size", "mode", "dpi", "rowsPerStrip", "sha256", "corners"):
        require(actual[field] == reference[field],
                f"{sample} 的 {field} 与规范参照不符：应为 {reference[field]}，实得 {actual[field]}")
    if expect_trace:
        require(not clean and reference["trace"]["sha256"] == report["traceSha256"], "轨迹与样张参照不符")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("file", type=Path)
    parser.add_argument("--clean-tiff", action="store_true", help="校验标准 TIFF 的精确标签集合和文件尾")
    parser.add_argument("--expected", type=Path, help="make_samples.py 生成的 manifest.json")
    parser.add_argument("--sample", help="预期底图（FTIF）或成图（标准 TIFF）的样张名")
    parser.add_argument("--expect-trace", action="store_true", help="同时比对样张记录的原始轨迹字节")
    args = parser.parse_args()
    require(bool(args.expected) == bool(args.sample) and (not args.expect_trace or args.expected),
            "--expected 与 --sample 须配对使用")
    report = verify(args.file, args.clean_tiff)
    if args.expected:
        check_reference(report, args.expected, args.sample, args.clean_tiff, args.expect_trace)
    print(json.dumps(report, ensure_ascii=False, indent=2))


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError, TypeError, KeyError, struct.error, zlib.error, Image.DecompressionBombError) as error:
        sys.exit(f"校验失败：{error}")
