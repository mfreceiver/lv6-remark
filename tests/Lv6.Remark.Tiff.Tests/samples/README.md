# TIFF 双读样张

`GateSamples` 自动验证 F-A、F-B、F-C 两种尾条带和 F-D 两种轨迹。有真实截图输入时再生成 F-B-real 和 F-D2。示例中的产物位于测试工程的忽略目录。

```bash
mkdir -p tests/Lv6.Remark.Tiff.Tests/bin/tiff-samples
sample_dir="$(realpath tests/Lv6.Remark.Tiff.Tests/bin/tiff-samples)"
# 将 3840×2160 的真实截图转换为紧凑 RGB24。
python3 -c 'from pathlib import Path; from PIL import Image; import sys; folder = Path(sys.argv[1]); im = Image.open(folder / "real-4k.png").convert("RGB"); assert im.size == (3840, 2160); (folder / "real-4k.rgb").write_bytes(im.tobytes())' "$sample_dir"
LV6_TIFF_SAMPLE_DIR="$sample_dir" dotnet test tests/Lv6.Remark.Tiff.Tests -c Release -p:Platform=x64 --filter FullyQualifiedName~GateSamples
sed -n '/^# pillow_verify.py$/,/^```$/p' tests/Lv6.Remark.Tiff.Tests/samples/README.md | sed '$d' > "$sample_dir/pillow_verify.py"
python3 "$sample_dir/pillow_verify.py" "$sample_dir"
```

```python
# pillow_verify.py
import hashlib
import io
import json
from pathlib import Path
import struct
import sys
import zlib

from PIL import Image, features

STANDARD = {256, 257, 258, 259, 262, 273, 274, 277, 278, 279, 282, 283, 284, 296, 317}
PRIVATE = {330, 65000, 65001, 65002, 65003, 65004}
SIZES = {2: 1, 3: 2, 4: 4, 5: 8, 7: 1, 13: 4}


def sha(data):
    return "sha256:" + hashlib.sha256(data).hexdigest()


def read_at(file, offset, length):
    file.seek(offset)
    data = file.read(length)
    assert len(data) == length
    return data


def ifd(file, offset):
    count, = struct.unpack("<H", read_at(file, offset, 2))
    table = read_at(file, offset + 2, count * 12 + 4)
    entries = {}
    for index in range(count):
        tag, kind, number, slot = struct.unpack_from("<HHI4s", table, index * 12)
        length = number * SIZES[kind]
        where, = struct.unpack("<I", slot)
        data = slot[:length] if length <= 4 else read_at(file, where, length)
        assert tag not in entries
        entries[tag] = (kind, number, data, offset + 2 + index * 12 + 8 if length <= 4 else where)
    assert struct.unpack_from("<I", table, count * 12) == (0,)
    return entries, offset + 2 + count * 12 + 4


def numbers(entry):
    kind, count, raw, _ = entry
    return struct.unpack("<" + {3: "H", 4: "I", 13: "I"}[kind] * count, raw)


class HeaderView(io.RawIOBase):
    def __init__(self, path, ifd_offset, overrides=None):
        self.file = path.open("rb")
        self.overrides = {4: struct.pack("<I", ifd_offset), **(overrides or {})}

    def seekable(self):
        return True

    def readable(self):
        return True

    def seek(self, offset, whence=0):
        return self.file.seek(offset, whence)

    def tell(self):
        return self.file.tell()

    def read(self, size=-1):
        start = self.tell()
        data = self.file.read(size)
        end = start + len(data)
        for offset, patch in self.overrides.items():
            first = max(start, offset)
            last = min(end, offset + len(patch))
            if first < last:
                data = data[:first - start] + patch[first - offset:last - offset] + data[last - start:]
        return data

    def close(self):
        self.file.close()
        super().close()


def decode(path, at, size, channels, overrides=None):
    with HeaderView(path, at, overrides) as data, Image.open(data, formats=["TIFF"]) as image:
        assert image.size == tuple(size)
        assert image.mode == ("RGB" if channels == 3 else "RGBA")
        assert image.n_frames == 1
        return image.copy()


def check_fields(tags, size, channels, target, dpi, private=False):
    required = STANDARD | ({338} if channels == 4 else set()) | (PRIVATE if private else set())
    assert set(tags) == required
    width, height = size
    assert (numbers(tags[256])[0], numbers(tags[257])[0]) == (width, height)
    assert numbers(tags[258]) == (8,) * channels
    for tag, value in [(259, 5), (262, 2), (274, 1), (277, channels), (284, 1), (296, 2), (317, 2)]:
        assert numbers(tags[tag]) == (value,), (tag, tags[tag])
    for tag, expected in zip((282, 283), dpi):
        num, denom = struct.unpack("<II", tags[tag][2])
        assert num / denom == expected
    if channels == 4:
        assert tags[338][:3] == (3, 1, b"\x02\x00")
    rows, = numbers(tags[278])
    assert rows == max(1, min(height, target // (width * channels)))
    blocks = (height + rows - 1) // rows
    offsets, counts = numbers(tags[273]), numbers(tags[279])
    assert len(offsets) == len(counts) == blocks
    assert min(counts) > 0
    return max(off + count for off, count in zip(offsets, counts)), height - (blocks - 1) * rows


def matte(image, background, coordinate):
    backdrop = Image.new("RGBA", image.size, (*background, 255))
    return Image.alpha_composite(backdrop, image).getpixel(coordinate)[:3]


def verify(sample):
    root, name = sample.parent, sample.stem
    expected = json.loads(sample.read_text())
    path = root / (name + ".ftif")
    flat = root / (name + ".tif")
    with path.open("rb") as file:
        assert read_at(file, 0, 4) == b"II*\0"
        parent, = struct.unpack("<I", read_at(file, 4, 4))
        tags, _ = ifd(file, parent)
        assert tags[330][0] in (4, 13) and tags[330][1] == 2
        bottom, thumb = numbers(tags[330])
        assert len({parent, bottom, thumb}) == 3 and min(parent, bottom, thumb) >= 8
        bottom_tags, _ = ifd(file, bottom)
        thumb_tags, _ = ifd(file, thumb)
    assert tags[65000][:3] == (2, 11, b"LV6-REMARK\0")
    assert tags[65001][:3] == (3, 1, b"\1\0")
    assert tags[65004][0] == 2 and tags[65004][2] == expected["app"].encode("ascii") + b"\0"
    assert tags[65002][0] == 7 and (tags[65002][1] > 65536) == expected["largeTrace"]
    trace = zlib.decompress(tags[65002][2], -zlib.MAX_WBITS)
    assert trace == (root / (name + ".trace")).read_bytes()
    assert tags[65003][0] == 2 and tags[65003][2][-1] == 0
    manifest = json.loads(tags[65003][2][:-1].decode("ascii"))
    assert manifest == {
        "v": expected["version"], "canvas": expected["canvas"], "base": expected["bottom"],
        "trace": expected["trace"], "composite": expected["composite"],
    }
    assert sha(trace) == manifest["trace"]
    size, channels, dpi, target = (expected[k] for k in ("canvas", "channels", "dpi", "stripTarget"))
    _, tail = check_fields(tags, size, channels, target, dpi, private=True)
    check_fields(bottom_tags, size, channels, target, dpi)
    check_fields(thumb_tags, expected["thumbnailSize"], 3, target, dpi)
    primary = decode(path, parent, size, channels)
    base = decode(path, bottom, size, channels)
    thumbnail = decode(path, thumb, expected["thumbnailSize"], 3)
    assert sha(primary.tobytes()) == manifest["composite"]
    assert sha(base.tobytes()) == manifest["base"]
    assert sha(thumbnail.tobytes()) == expected["thumbnail"]

    with flat.open("rb") as file:
        assert read_at(file, 0, 4) == b"II*\0"
        flat_at, = struct.unpack("<I", read_at(file, 4, 4))
        flat_tags, table_end = ifd(file, flat_at)
        strips_end, _ = check_fields(flat_tags, size, channels, target, dpi)
        external_end = max(entry[3] + len(entry[2]) for entry in flat_tags.values())
        file.seek(max(table_end, strips_end, external_end))
        assert file.read() in (b"", b"\x00")
    flat_pixels = decode(flat, flat_at, size, channels)
    assert flat_pixels.tobytes() == primary.tobytes()
    if name in ("F-A", "F-D2"):
        coordinate = (1, 0) if name == "F-A" else (3840, 0)
        for image in (primary, base, flat_pixels):
            assert image.getpixel(coordinate) == (128, 64, 32, 128)
            assert matte(image, (0, 0, 0), coordinate) == (64, 32, 16)
            assert matte(image, (255, 255, 255), coordinate) == (191, 159, 143)
        associated = decode(path, parent, size, 4, {tags[338][3]: b"\x01\x00"})
        assert matte(associated, (0, 0, 0), coordinate) != (64, 32, 16)
        assert matte(associated, (255, 255, 255), coordinate) != (191, 159, 143)
    if name == "F-D2":
        assert (size, tail) == ([3841, 2161], 17)
    if name == "F-B-real":
        assert primary.tobytes() == (root / "real-4k.rgb").read_bytes()
    print(name, sha(path.read_bytes()), (parent, bottom, thumb), f"tail={tail}", f"deflate={tags[65002][1]}")


print("Pillow", Image.__version__, "libtiff", features.version("libtiff"))
folder = Path(sys.argv[1])
samples = sorted(folder.glob("F-*.json"))
assert {sample.stem for sample in samples} == {"F-A", "F-B", "F-B-real", "F-C", "F-C-even", "F-D", "F-D-empty", "F-D2"}
for sample in samples:
    verify(sample)
```

## Linux 实测记录

用 Xvfb 21.1.16 启动 3840×2160×24 屏幕，运行 lv6-remark，打开一张示例 PNG 截图。窗口绘制完成后用 `xwd -root` 捕获整屏，经 Pillow 将屏幕 BGR 行转换为紧凑 RGB24。截图只含应用示例资源。F-B-real 直接采用该截图，F-D2 在右边和下方各添一像素，加入半透明哨兵和固定种子 121203 的 24,576 个浮点坐标。截图 RGB24 的 SHA-256 为 `8bedf1a1415cd2aa1ba89cf76994155806553a6467cf630574fb2e822c5b4303`。

LibTiff.Net 2.4.660 与 Pillow 13.0.0（LibTIFF 4.7.2）均解出下表的三个目录。规范行、五个私有标签、画布、三个清单哈希及干净 TIFF 均通过。F-A 和 F-D2 的非饱和半透明像素，在黑底得到 (64,32,16)，在白底得到 (191,159,143)。把 338 改成 1 后，两种底色均检出色差。Windows 照片、IrfanView 和 ImageMagick 的后缀与主图兼容性待实机验证。

| 样张 | IFD0、底图、缩略图偏移 | 尾条带行数 | 压缩轨迹字节数 | 工程 SHA-256 |
| --- | --- | ---: | ---: | --- |
| F-A | 15078、30932、43214 | 3 | 176 | `f9753ef3c2b0caed2f47a040bca69af4f643047dc9e07a08c9633f9e100ae88b` |
| F-B | 1966760、3934808、3963060 | 16 | 176 | `409ec999994fb9b4ac390fa52c535b8c720de45a1e1badf73762acf30e3fe79a` |
| F-B-real | 210538、422368、425506 | 16 | 176 | `2d00acf9f0a5b0aed6da9391d5960be94c0c4f6f5cd45e5924804301e5be3acb` |
| F-C | 760、2286、3262 | 1 | 174 | `8efaf7929210ff80546ee3bf940b64e188edb0279a042f15469270cfcd195693` |
| F-C-even | 738、2234、3180 | 32 | 174 | `c92a81bc2adab5e72ea677de9fc6572bd0f9162360bcf4dc17dac9c92f70a1f5` |
| F-D | 5014、268888、274118 | 19 | 258269 | `32bbe6049811346845b588840cf79d37ca967d4de0dae27ce38108317a6a91da` |
| F-D-empty | 5014、10794、16024 | 19 | 175 | `d2d4fb052ba347c4f72d06b92d57def3b13206cf02e269c1cc3843a82657a3bb` |
| F-D2 | 252960、766508、769660 | 17 | 259459 | `faadef2d9a3786ccfe353b339bf4b3b412606335aa6f01a7f445ebc25f7d0008` |


## Linux 双读复验

用 Xvfb 21.1.16 启动 3840×2160×24 屏幕，最大化集成后的编辑窗口并打开仓库内的示例图片。用 `xwd -root` 截取真实绘制的桌面，按采集到的 15,360 字节步幅和 RGB 掩码转换为紧凑 RGB24。截图 RGB24 的 SHA-256 为 `1f79705d6c104f3ba44fb91a19a61d7788aad522ad334518a6c3f647c3ba2651`。

按本页开头的命令用真实 `FtifWriter` 生成八份 FTIF 与八份平面 TIFF。配置里的 `sample_dir` 可以指向 `/tmp`。测试通过 LibTiff.Net 2.4.660 逐行验证三个目录、原始轨迹和清单。随后从仓库根执行独立校验。

```bash
mkdir -p "$sample_dir/reports"
for sample in "$sample_dir"/F-*.ftif; do
    python3 tools/verify_ftif.py "$sample" > "$sample_dir/reports/$(basename "$sample").json" || exit 1
done
for sample in "$sample_dir"/F-*.tif; do
    python3 tools/verify_ftif.py --clean-tiff "$sample" > "$sample_dir/reports/$(basename "$sample").json" || exit 1
done
```

Pillow 13.0.0（LibTIFF 4.7.2）通过全部工程和标准 TIFF 校验。独立脚本固定使用 TIFF 插件，解决 Pillow 自动识别时误选其他插件的问题。附录脚本的半透明对照也通过，ExtraSamples=2 的哨兵在黑底得到 (64,32,16)，在白底得到 (191,159,143)。改为 ExtraSamples=1 时，两组均检出色差。

| 样张 | 像素尺寸 | IFD0、底图、缩略图偏移 | 尾条带 / 每条行数 | 压缩轨迹字节数 | 工程 SHA-256 |
| --- | --- | --- | --- | ---: | --- |
| F-B-real | 3840×2160 RGB | 521428、1043996、1047802 | 16 / 32 | 176 | `9d6b00143e45ef574753863f713da63c030cee30c2fbacf366da8019f1eea6d5` |
| F-D2 | 3841×2161 RGBA | 671514、1603614、1607434 | 17 / 32 | 259459 | `5e3002f8b61837dca4815154336aa866c72091a6102ae62d08edc61250e2cbbe` |

其余六份样张的偏移、尾条带和哈希与前述表格一致。继续使用双 SubIFD v1。
