#!/usr/bin/env python3
"""把 assets/icons/format/*.svg 换算成应用内的兜底格式图标几何（tools/gen_format_icons.py）。

SVG 母版绘制在 128×128 网格上；这里把两条路径（徽章、字母）等比换算到 24×24 坐标系，
生成 src/Lv6.Remark/Presentation/Theming/FormatIcons.cs。颜色不进入几何，由主题画刷
Format{Ftif,Tif,Png,Jpg,Bmp}{Background,Foreground}Brush 提供。

用法：python3 tools/gen_format_icons.py
"""

from __future__ import annotations

import re
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
ICON_DIR = ROOT / "assets" / "icons" / "format"
TARGET = ROOT / "src" / "Lv6.Remark" / "Presentation" / "Theming" / "FormatIcons.cs"

FORMATS = [("ftif", "Ftif"), ("tif", "Tif"), ("png", "Png"), ("jpg", "Jpg"), ("bmp", "Bmp")]
SOURCE_SIZE = 128.0
TARGET_SIZE = 24.0
NUMBER = re.compile(r"-?\d+(?:\.\d+)?")


def scale_path(path: str) -> str:
    """等比缩放路径里的全部数值（绝对坐标与相对增量都按同一比例缩放）。"""
    def replace(match: re.Match[str]) -> str:
        value = float(match.group(0)) * TARGET_SIZE / SOURCE_SIZE
        text = f"{value:.6f}".rstrip("0").rstrip(".")
        return "0" if text in ("-0", "") else text

    return NUMBER.sub(replace, re.sub(r"\s+", " ", path.strip()))


def read_paths(name: str) -> tuple[str, str]:
    svg = (ICON_DIR / f"{name}.svg").read_text(encoding="utf-8")
    paths = re.findall(r'<path[^>]*\bd="([^"]+)"', svg)
    if len(paths) != 2:
        raise SystemExit(f"{name}.svg 应包含徽章与字母两条路径，实际 {len(paths)} 条")
    return scale_path(paths[0]), scale_path(paths[1])


def build() -> str:
    fields = []
    cases = []
    for name, token in FORMATS:
        badge, letters = read_paths(name)
        fields.append(
            f'    public static readonly Geometry {token}Badge = Geometry.Parse("{badge}");\n'
            f'    public static readonly Geometry {token}Letters = Geometry.Parse("{letters}");\n'
        )
        cases.append(f'            "{token.upper()}" => ({token}Badge, {token}Letters),')
    head = "namespace Lv6.Remark.Presentation.Theming;\n\nusing Avalonia.Media;\n\n"
    summary = (
        "/// <summary>\n"
        "/// 文件格式的兜底图标几何（24×24 坐标系）：徽章与字母分离，颜色由主题画刷\n"
        "/// Format{Ftif,Tif,Png,Jpg,Bmp}BackgroundBrush / ForegroundBrush 提供。\n"
        "/// 由 tools/gen_format_icons.py 根据 assets/icons/format/*.svg 生成，请勿手工修改。\n"
        "/// </summary>\n"
    )
    body = (
        "internal static class FormatIcons\n{\n"
        + "".join(fields)
        + "\n"
        + "    /// <summary>返回指定格式短名（FTIF、TIF、PNG、JPG、BMP）的徽章与字母几何；未知格式使用 BMP。</summary>\n"
        + "    public static (Geometry Badge, Geometry Letters) Get(string format) => format switch\n    {\n"
        + "\n".join(cases)
        + "\n        _ => (BmpBadge, BmpLetters),\n    };\n}\n"
    )
    return head + summary + body


def main() -> None:
    TARGET.write_text(build(), encoding="utf-8", newline="\n")
    print(f"Wrote {TARGET.relative_to(ROOT)}")


if __name__ == "__main__":
    main()
