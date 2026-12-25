#!/usr/bin/env python3
"""扫描 .resx、.axaml 和 .cs 中疑似未中文化的用户可见英文文案。

豁免标记方式：
- .axaml / .resx：在当前行或上一行添加 `<!-- i18n-ignore: 原因 -->`
- .cs：在当前行或上一行添加 `// i18n-ignore: 原因`
"""

import argparse
from dataclasses import dataclass
from pathlib import Path
import re
import sys
import xml.etree.ElementTree as ET


AXAML_TEXT_ATTRS = (
    "Content",
    "Header",
    "Text",
    "ToolTip.Tip",
    "Title",
    "Watermark",
    "PlaceholderText",
    "AutomationProperties.Name",
    "Label",
    "OffContent",
    "OnContent",
)

AXAML_ATTR_RE = re.compile(
    r"\b(" + "|".join(re.escape(a) for a in AXAML_TEXT_ATTRS) + r')\s*=\s*"([^"]*)"'
)
AXAML_INNER_RE = re.compile(r"<([A-Za-z0-9_.:]+)[^>]*>([^<{}\n]+)</\1>")
AXAML_RESOURCE_TAGS = {
    "FontFamily", "FontWeight", "Color", "SolidColorBrush", "x:Double", "x:String",
    "Thickness", "CornerRadius", "BoxShadows", "Geometry", "KeyTime",
}

HAS_CJK_RE = re.compile(r"[\u4e00-\u9fff]")
ENGLISH_WORD_RE = re.compile(r"[A-Za-z]{2,}")
CS_STRING_RE = re.compile(r'(\$?@?)"')
STRINGS_REF_RE = re.compile(r"\bStrings\.([A-Za-z0-9_]+)\b")
INTERP_EXPR_RE = re.compile(r"\{\{|\}\}|\{[^{}]*\}")


def extract_cs_strings(line: str) -> list[tuple[bool, str]]:
    """提取单行 C# 字符串字面量，跳过插值表达式内的嵌套引号。"""
    results: list[tuple[bool, str]] = []
    i = 0
    n = len(line)
    while i < n:
        ch = line[i]
        if ch == "/" and i + 1 < n and line[i + 1] == "/":
            break
        if ch in ('"', '$', '@'):
            is_interp = False
            is_verbatim = False
            j = i
            while j < n and line[j] in ('$', '@'):
                if line[j] == '$':
                    is_interp = True
                if line[j] == '@':
                    is_verbatim = True
                j += 1
            if j < n and line[j] == '"':
                j += 1
                chars: list[str] = []
                brace_depth = 0
                while j < n:
                    c = line[j]
                    if is_interp and c == '{':
                        if j + 1 < n and line[j + 1] == '{':
                            j += 2
                            continue
                        brace_depth += 1
                        j += 1
                        continue
                    if is_interp and brace_depth > 0:
                        if c == '}':
                            brace_depth -= 1
                        elif c == '"':
                            j += 1
                            while j < n and line[j] != '"':
                                if line[j] == '\\':
                                    j += 1
                                j += 1
                        j += 1
                        continue
                    if is_verbatim:
                        if c == '"':
                            if j + 1 < n and line[j + 1] == '"':
                                chars.append('"')
                                j += 2
                                continue
                            j += 1
                            break
                        chars.append(c)
                        j += 1
                    else:
                        if c == '\\' and j + 1 < n:
                            chars.append(line[j:j + 2])
                            j += 2
                            continue
                        if c == '"':
                            j += 1
                            break
                        chars.append(c)
                        j += 1
                results.append((is_interp, "".join(chars)))
                i = j
                continue
        i += 1
    return results

# 合法技术常量、格式名、协议关键字、单位与字体名（不视作用户英文界面文案）
ALLOWED_EXACT = {
    "FTIF", "TIF", "TIFF", "PNG", "JPG", "JPEG", "BMP",
    "RGB", "RGBA", "BGRA", "RGB24", "RGBA32", "LZW", "DPI", "KB", "MB", "px",
    "SimHei", "Microsoft YaHei", "Microsoft YaHei UI", "Segoe UI",
    "Cascadia Mono", "Consolas", "Arial", "Inter",
    "lv6-remark", "LV6-REMARK", "Light", "Dark", "Default",
    "I, II, III ...", "i, ii, iii ...",
    "JFIF\\0", "Exif\\0\\0", "Transparent",
}

ALLOWED_PREFIXES = (
    "avares://", "http://", "https://", "Lv6.", "ShareX.",
    "System.", "Microsoft.", "application/", "image/",
    "*.", ".", "#", "sha256:", "Local\\", "lv6-remark-",
)

UI_LINE_HINTS = (
    "ShowNotification", "ShowTaskActionNotification", "ShowStartupError",
    "ShowFailureAsync", "ReportBrowserError", "ReportNavigationStatus",
    "ToolTip.SetTip", "AutomationProperties.SetName",
    "FilePickerFileType", "FilePickerOpenOptions", "FolderPickerOpenOptions",
    "FilePickerSaveOptions", "MessageBoxW", "SaveChoiceDialog",
    "ConfirmationDialogViewModel", "AnnotationToolItem",
    "WindowTitle", "EditorTitle", "Title =", "Header =",
    "ReportError", "ReportWarning", "ReportDiagnostic",
)

NON_UI_LINE_HINTS = (
    "FindControl<", "FindResource", "TryFindResource", "TryGetResource",
    "GetProperty(", "TryGetProperty(", "ValueTextEquals(",
    "WriteString(", "WriteNumber(", "WriteBoolean(", "WritePropertyName(",
    "JsonPropertyName(", "DllImport(", "InternalsVisibleTo(",
    "Classes.Add(", "Classes.Remove(", "Classes.Set(", "Classes =",
    "Resources[", "Path.Combine(", "EnumerateFiles(",
    "GetInteractionCacheKey", "ToString(", "StartsWith(", "EndsWith(",
)


@dataclass(frozen=True)
class Finding:
    path: str
    line: int
    kind: str
    text: str
    exempt_reason: str | None = None


def has_ignore_marker(lines: list[str], line_no: int) -> str | None:
    for idx in (line_no - 1, line_no - 2):
        if 0 <= idx < len(lines):
            m = re.search(r"i18n-ignore(?:\s*:\s*(.+?))?(?:-->|$)", lines[idx])
            if m:
                reason = (m.group(1) or "已标记豁免").strip()
                return reason
    return None


def strip_interpolation(val: str) -> str:
    return INTERP_EXPR_RE.sub(" ", val)


def is_suspicious_english(text: str, is_interpolated: bool = False) -> bool:
    s = strip_interpolation(text) if is_interpolated else text
    s = s.strip()
    if not s:
        return False
    if s in ALLOWED_EXACT or any(s.startswith(p) for p in ALLOWED_PREFIXES):
        return False
    if HAS_CJK_RE.search(s):
        return False
    # 剥离常见单位与产品名后再次检查是否仍有英文词
    tokens = [w for w in ENGLISH_WORD_RE.findall(s) if w not in ALLOWED_EXACT]
    if not tokens:
        return False
    return True


def scan_resx(root: Path) -> tuple[list[Finding], dict[str, str], int]:
    findings: list[Finding] = []
    entries: dict[str, str] = {}
    resx_files = sorted(
        p for p in (root / "src").rglob("*.resx")
        if "/obj/" not in p.as_posix() and "/bin/" not in p.as_posix()
    )
    for resx in resx_files:
        rel = resx.relative_to(root).as_posix()
        if resx.name != "Strings.resx":
            findings.append(Finding(rel, 1, "resx-culture", f"禁止额外附属资源文件: {resx.name}"))
            continue
        lines = resx.read_text(encoding="utf-8").splitlines()
        tree = ET.fromstring("\n".join(lines))
        for data in tree.findall("data"):
            name = data.attrib.get("name", "")
            val_elem = data.find("value")
            val = (val_elem.text or "") if val_elem is not None else ""
            entries[name] = val
            if is_suspicious_english(val):
                line_no = next(
                    (i for i, l in enumerate(lines, 1) if f'name="{name}"' in l),
                    1,
                )
                findings.append(Finding(rel, line_no, "resx", f"{name} = {val!r}", has_ignore_marker(lines, line_no)))
    return findings, entries, len(resx_files)


def scan_designer(root: Path, entries: dict[str, str]) -> list[Finding]:
    findings: list[Finding] = []
    designer = root / "src/Lv6.Remark/Localization/Strings.Designer.cs"
    if not designer.exists():
        return [Finding("src/Lv6.Remark/Localization/Strings.Designer.cs", 1, "resx-sync", "缺少 Strings.Designer.cs")]
    text = designer.read_text(encoding="utf-8")
    props = set(re.findall(r"public static string ([A-Za-z0-9_]+)\s*\{", text))
    for key in sorted(set(entries) - props):
        findings.append(Finding(designer.relative_to(root).as_posix(), 1, "resx-sync", f"Designer 缺少属性: {key}"))
    for key in sorted(props - set(entries)):
        findings.append(Finding(designer.relative_to(root).as_posix(), 1, "resx-sync", f"Strings.resx 缺少键: {key}"))
    return findings


def scan_axaml(root: Path, resx_keys: set[str]) -> tuple[list[Finding], int]:
    findings: list[Finding] = []
    files = sorted(
        p for p in (root / "src").rglob("*.axaml")
        if "/obj/" not in p.as_posix() and "/bin/" not in p.as_posix()
    )
    for path in files:
        rel = path.relative_to(root).as_posix()
        lines = path.read_text(encoding="utf-8").splitlines()
        in_comment = False
        for i, line in enumerate(lines, 1):
            stripped = line.strip()
            if "<!--" in stripped and "-->" not in stripped:
                in_comment = True
            if in_comment:
                if "-->" in stripped:
                    in_comment = False
                continue
            if stripped.startswith("<!--"):
                continue

            for m in STRINGS_REF_RE.finditer(line):
                key = m.group(1)
                if key not in resx_keys:
                    findings.append(Finding(rel, i, "missing-resx-key", f"Strings.{key}"))

            for m in AXAML_ATTR_RE.finditer(line):
                attr, val = m.group(1), m.group(2)
                if val.startswith("{") and val.endswith("}"):
                    continue
                if is_suspicious_english(val):
                    findings.append(Finding(rel, i, f"axaml:{attr}", f'{attr}="{val}"', has_ignore_marker(lines, i)))

            for m in AXAML_INNER_RE.finditer(line):
                tag, inner = m.group(1), m.group(2).strip()
                if tag in AXAML_RESOURCE_TAGS:
                    continue
                if is_suspicious_english(inner):
                    findings.append(Finding(rel, i, f"axaml:inner<{tag}>", repr(inner), has_ignore_marker(lines, i)))
    return findings, len(files)


def scan_cs(root: Path, resx_keys: set[str]) -> tuple[list[Finding], int]:
    findings: list[Finding] = []
    files = sorted(
        p for p in (root / "src").rglob("*.cs")
        if "/obj/" not in p.as_posix()
        and "/bin/" not in p.as_posix()
        and not p.name.endswith("Strings.Designer.cs")
        and not p.name.endswith("LucideIcons.cs")
    )
    for path in files:
        rel = path.relative_to(root).as_posix()
        lines = path.read_text(encoding="utf-8").splitlines()
        in_block_comment = False
        for i, line in enumerate(lines, 1):
            s = line.strip()
            if "/*" in s and "*/" not in s:
                in_block_comment = True
            if in_block_comment:
                if "*/" in s:
                    in_block_comment = False
                continue
            if not s or s.startswith("//") or s.startswith("*") or s.startswith("#") or s.startswith("["):
                continue

            for m in STRINGS_REF_RE.finditer(line):
                key = m.group(1)
                if key not in resx_keys:
                    findings.append(Finding(rel, i, "missing-resx-key", f"Strings.{key}"))

            if any(h in line for h in NON_UI_LINE_HINTS):
                continue

            is_ui_line = any(h in line for h in UI_LINE_HINTS)
            for is_interp, val in extract_cs_strings(line):
                if not is_suspicious_english(val, is_interpolated=is_interp):
                    continue
                stripped_val = strip_interpolation(val).strip() if is_interp else val.strip()
                if not is_ui_line and " " not in stripped_val and not stripped_val.endswith("."):
                    continue
                if re.match(r"^[A-Za-z0-9_.:/{}-]+$", stripped_val) and " " not in stripped_val:
                    continue
                findings.append(Finding(rel, i, "cs:ui" if is_ui_line else "cs:phrase", repr(val), has_ignore_marker(lines, i)))
    return findings, len(files)


def main() -> int:
    parser = argparse.ArgumentParser(description="检查 lv6-remark 界面文案中文化完整性。")
    parser.add_argument("--root", type=Path, default=Path(__file__).resolve().parent.parent, help="仓库根目录")
    parser.add_argument("--show-exempted", action="store_true", help="同时输出已豁免的条目")
    args = parser.parse_args()

    root = args.root.resolve()
    resx_findings, entries, resx_count = scan_resx(root)
    designer_findings = scan_designer(root, entries)
    axaml_findings, axaml_count = scan_axaml(root, set(entries))
    cs_findings, cs_count = scan_cs(root, set(entries))

    all_findings = resx_findings + designer_findings + axaml_findings + cs_findings
    active = [f for f in all_findings if f.exempt_reason is None]
    exempted = [f for f in all_findings if f.exempt_reason is not None]

    print(f"扫描完成: {resx_count} 个 .resx ({len(entries)} 条), {axaml_count} 个 .axaml, {cs_count} 个 .cs")
    print(f"未豁免疑点: {len(active)} 条 | 已豁免: {len(exempted)} 条")

    if active:
        print("\n[未豁免疑点]")
        for f in active:
            print(f"  {f.path}:{f.line} [{f.kind}] {f.text}")

    if args.show_exempted and exempted:
        print("\n[已豁免条目]")
        for f in exempted:
            print(f"  {f.path}:{f.line} [{f.kind}] {f.text} (原因: {f.exempt_reason})")

    return 1 if active else 0


if __name__ == "__main__":
    sys.exit(main())
