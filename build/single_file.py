"""读取 .NET 10 发布的未压缩 v6 单文件清单，遇到未知格式即拒绝出包。"""

import io
import json
from pathlib import Path
import struct
import sys

NATIVE_DLLS = {"libSkiaSharp.dll", "libHarfBuzzSharp.dll", "av_libglesv2.dll"}
SIGNATURE = bytes.fromhex("8b1202b96a612038727b930214d7a03213f5b9e6efae3318ee3b2dce24b36aae")


def read_bundle(data):
    stream = io.BytesIO(data)

    def read(fmt):
        size = struct.calcsize(fmt)
        chunk = stream.read(size)
        if len(chunk) != size:
            raise ValueError("单文件清单截断")
        return struct.unpack(fmt, chunk)

    def string():
        length = 0
        for shift in range(0, 35, 7):
            byte, = read("B")
            length |= (byte & 127) << shift
            if not byte & 128:
                value = stream.read(length)
                if len(value) == length:
                    return value.decode("utf-8")
                break
        raise ValueError("单文件字符串长度无效")

    marker = data.index(SIGNATURE)
    stream.seek(marker - 8)
    header, = read("<Q")
    if not marker < header < len(data):
        raise ValueError("单文件清单位置无效")
    stream.seek(header)
    major, minor, count = read("<III")
    if (major, minor) != (6, 0) or not 0 < count <= 10000:
        raise ValueError("不支持的单文件清单版本或条目数")
    string()  # bundle ID
    deps, deps_size, config, config_size, flags = read("<QQQQQ")
    if flags:
        raise ValueError("拒绝全量解包或未知的单文件标志")
    files = {}
    for _ in range(count):
        offset, size, compressed, kind = read("<QQQB")
        path = string()
        if compressed or offset + size > header or path in files or not size or kind not in (1, 3, 4) or path in NATIVE_DLLS:
            raise ValueError(f"单文件条目无效：{path}")
        files[path] = data[offset:offset + size]
    for suffix, start, length in (("runtimeconfig", config, config_size), ("deps", deps, deps_size)):
        if not length or files.get(f"lv6-remark.{suffix}.json") != data[start:start + length]:
            raise ValueError(f"缺少或错位的 {suffix}")
    return files


def verify_app(app):
    required = NATIVE_DLLS | {"lv6-remark.exe"}
    actual = {p.name for p in app.iterdir() if p.suffix.lower() != ".pdb"}
    if actual != required:
        raise ValueError(f"桌面发布文件不符，缺少 {required - actual}，多出 {actual - required}")
    for name in NATIVE_DLLS:
        with (app / name).open("rb") as stream:
            if stream.read(2) != b"MZ":
                raise ValueError(f"原生库格式错误：{name}")
    files = read_bundle((app / "lv6-remark.exe").read_bytes())
    for name in ("lv6-remark.dll", "Lv6.Remark.dll", "Lv6.Remark.Tiff.dll"):
        if name not in files:
            raise ValueError(f"单文件缺少 {name}")
    for name in files:
        if name.lower().startswith(("microsoft.codeanalysis", "microsoft.build", "lv6.remark.staticaudit")) or any(
                part in name.lower() for part in ("coverlet", ".tests.", "xunit", "testhost", "avalonia.headless",
                                                  "coreclr.dll", "system.private.corelib.dll")):
            raise ValueError(f"单文件包含禁入资产：{name}")
    return json.loads(files["lv6-remark.runtimeconfig.json"].decode("utf-8-sig"))["runtimeOptions"]


def check_runtime(config, runtime):
    if (config.get("tfm") != "net10.0" or config.get("rollForward") != "LatestPatch"
            or "includedFrameworks" in config or "frameworks" in config
            or config.get("framework") != {"name": "Microsoft.NETCore.App", "version": runtime}):
        raise ValueError(f"运行时配置不符合框架依赖版要求：{config}")


if __name__ == "__main__":
    check_runtime(verify_app(Path(sys.argv[1])), sys.argv[2])
