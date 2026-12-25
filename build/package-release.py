"""核查发布目录并打包应用；调试符号默认不产出，仅显式要求时单独打包。"""

import hashlib
import json
from pathlib import Path
import shutil
import sys
import zipfile

from single_file import check_runtime, verify_app

RUNTIME_FILES = {
    "coreclr.dll", "libcoreclr.so", "hostfxr.dll", "libhostfxr.so",
    "hostpolicy.dll", "libhostpolicy.so", "system.private.corelib.dll",
}


def require(condition, message):
    if not condition:
        raise ValueError(message)


def require_files(directory, *names):
    for name in names:
        require((directory / name).is_file(), f"缺少发布文件 {name}")


def write_archives(stage, directory, name, executable, with_symbols, linux=False):
    editor_cli = executable == "lv6-remark-cli"
    images = []
    symbols = []
    for path in sorted(directory.rglob("*")):
        if not path.is_file():
            continue
        relative = path.relative_to(directory).as_posix()
        # 名称带 .tests. 的都是测试程序集及其附属文件（deps.json、runtimeconfig.json 等）。
        require(not relative.lower().startswith(("runtimes/win" if linux else "runtimes/linux", "runtimes/osx"))
                and path.suffix.lower() not in {".exe" if linux else ".so", ".dylib", ".bat", ".ps1", ".sh", ".py", ".msi"}
                and path.name.lower() not in RUNTIME_FILES
                and ".tests." not in path.name.lower()
                and not any(text in path.name.lower() for text in ("coverlet", "xunit", "testhost"))
                and ("avalonia.headless" not in relative.lower() or
                     (editor_cli and relative == "Avalonia.Headless.dll")),
                f"包内含开发工具、测试或不兼容平台的资产：{relative}")
        # 调试符号不随应用包发布；只有显式要求时才单独打包。
        if path.suffix.lower() == ".pdb":
            if with_symbols:
                symbols.append(path)
            continue
        images.append(path)

    archives = [(f"{name}.zip", images)]
    if with_symbols:
        require((directory / f"{executable}.pdb") in symbols, f"缺少 {executable} 调试符号")
        archives.append((f"{name}-symbols.zip", symbols))
    for archive_name, files in archives:
        target = stage / archive_name
        with zipfile.ZipFile(target, "w", zipfile.ZIP_DEFLATED) as archive:
            for path in files:
                archive.write(path, path.relative_to(directory))
        with zipfile.ZipFile(target) as archive:
            require(archive.testzip() is None, f"{archive_name} 的 CRC 校验失败")
        with target.open("rb") as stream:
            digest = hashlib.file_digest(stream, "sha256").hexdigest()
        print(f"{archive_name}  {target.stat().st_size:,} bytes  SHA256 {digest}")


def pack(stage, root, name, runtime, with_symbols):
    app = stage / "app"
    check_runtime(verify_app(app), runtime)
    for asset in ("README.md", "LICENSE", "THIRD_PARTY_NOTICES.md", "运行环境.txt"):
        shutil.copyfile(root / asset, app / asset)
    environment = app / "运行环境.txt"
    explanation = environment.read_text(encoding="utf-8")
    require(runtime in explanation, "运行环境.txt 未记录实际发布要求")
    write_archives(stage, app, name, "lv6-remark", with_symbols)

    for rid in ("linux-x64", "win-x64"):
        cli = stage / rid
        linux = rid == "linux-x64"
        host = "ftif2tif" if linux else "ftif2tif.exe"
        check_runtime(json.loads((cli / "ftif2tif.runtimeconfig.json").read_text(encoding="utf-8-sig"))["runtimeOptions"], runtime)
        require_files(cli, host, "ftif2tif.dll", "ftif2tif.deps.json",
                      "Lv6.Remark.Tiff.dll", "BitMiracle.LibTiff.NET.dll")
        require(not list(cli.glob("Avalonia*")) and not (cli / "Lv6.Remark.dll").exists(),
                "命令行包不得引入桌面界面")
        if linux:
            (cli / host).chmod(0o755)
        shutil.copyfile(root / "LICENSE", cli / "LICENSE")
        shutil.copyfile(root / "THIRD_PARTY_NOTICES.md", cli / "THIRD_PARTY_NOTICES.md")
        shutil.copyfile(root / "cli/README.md", cli / "README.md")
        cli_name = name.replace("lv6-remark-", "lv6-remark-ftif2tif-", 1).replace("win-x64", rid)
        write_archives(stage, cli, cli_name, "ftif2tif", with_symbols, linux)

        editor = stage / f"cli-{rid}"
        entry = "lv6-remark-cli" if linux else "lv6-remark-cli.exe"
        config = json.loads((editor / "lv6-remark-cli.runtimeconfig.json").read_text(encoding="utf-8-sig"))["runtimeOptions"]
        check_runtime(config, runtime)
        require(config.get("configProperties", {}).get("System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault") is True,
                "标注命令行必须保留反射 JSON 支持")
        require_files(editor, entry, "lv6-remark-cli.dll", "lv6-remark-cli.deps.json", "Avalonia.Headless.dll",
                      "Avalonia.Skia.dll", "Lv6.Remark.dll", "Lv6.Remark.Tiff.dll",
                      "libSkiaSharp.so" if linux else "libSkiaSharp.dll",
                      "libHarfBuzzSharp.so" if linux else "libHarfBuzzSharp.dll")
        require(not any((editor / name).exists() for name in RUNTIME_FILES),
                "标注命令行不得随包携带运行时")
        require(not (editor / "Avalonia.DesignerSupport.dll").exists(),
                "标注命令行不得包含设计器支持")
        if linux:
            (editor / entry).chmod(0o755)
        for asset in ("LICENSE", "THIRD_PARTY_NOTICES.md", "cli/SKILL.md", "cli/operations.schema.json"):
            shutil.copyfile(root / asset, editor / Path(asset).name)
        for folder in ("examples", "fonts"):
            shutil.copytree(root / "cli" / folder, editor / folder)
        write_archives(stage, editor, cli_name.replace("-ftif2tif-", "-cli-"), "lv6-remark-cli", with_symbols, linux)


if __name__ == "__main__":
    if len(sys.argv) not in (5, 6):
        sys.exit("用法：package-release.py STAGE ROOT APP_NAME RUNTIME [--with-symbols]")
    with_symbols = len(sys.argv) == 6
    if with_symbols and sys.argv[5] != "--with-symbols":
        sys.exit(f"未知参数：{sys.argv[5]}")
    _, stage_arg, root_arg, package_name, version = sys.argv[:5]
    try:
        pack(Path(stage_arg), Path(root_arg), package_name, version, with_symbols)
    except (OSError, ValueError, KeyError) as error:
        sys.exit(f"发布检查失败：{error}")
