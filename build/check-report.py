#!/usr/bin/env python3
"""统一门禁 build/check.sh 的辅助工具，只依赖标准库。

用法：
  check-report.py counts <trx>...                 各套件通过数；任一未通过、未执行或没有测试即退出 1
  check-report.py classes <trx> <测试类>...       核对 TRX 里的测试类集合与快检集清单完全一致
  check-report.py coverage <cobertura.xml>...     各程序集与关键文件的覆盖率（Markdown 表格）
  check-report.py package <目录>                  核对目录内发布 ZIP 不含 coverlet、测试程序集及其附属文件，
                                                  也不含经过 Coverlet 插桩的程序集
  check-report.py clean-modules <目录>...         核对测试输出目录里的程序集没有残留 Coverlet 插桩
  check-report.py publish <暂存包> <目标目录>     同一文件系统内原子替换发布证据目录（失败回滚旧证据）
  check-report.py lock [--nonblock|--wait] --owner <check|test> <锁文件> -- <命令...>
                                                  持工作区锁独占运行命令；子进程不继承锁
  check-report.py lock-held <锁文件>              当前进程是否运行在持有该锁的命令里（是则退出 0）

任一核对不满足即以退出码 1 结束；参数不足、参数错误或未知子命令把本说明写到标准错误并以退出码 2 结束。
"""

import fcntl
import fnmatch
import os
import re
import secrets
import shutil
import signal
import subprocess
import sys
import time
import zipfile
import xml.etree.ElementTree as ET
from pathlib import Path

TRX = "{http://microsoft.com/schemas/VisualStudio/TeamTest/2010}"
CONDITION = re.compile(r"\((\d+)/(\d+)\)")

# 发布包禁入的名称片段，与 build/package-release.py 的 write_archives 保持一致：
# 名称含 .tests. 的任何文件（测试程序集及其 deps.json、runtimeconfig.json 等附属文件）同样禁入。
FORBIDDEN = ("coverlet", "xunit", "testhost", "avalonia.headless", ".tests.")

# 程序集名 → 工程目录名：Cobertura 的 filename 相对 src/ 时带工程目录前缀。
PROJECT_DIR = {"lv6-remark": "Lv6.Remark.App", "Lv6.Remark": "Lv6.Remark", "Lv6.Remark.Tiff": "Lv6.Remark.Tiff"}

# 关键文件：(分组, 程序集, 相对工程目录的路径模式)。
KEY_FILES = (
    ("保存流程", "Lv6.Remark", "Presentation/Services/Save*.cs"),
    ("TIFF 编解码", "Lv6.Remark", "Presentation/Services/FtifCodec.cs"),
    ("TIFF 编解码", "Lv6.Remark.Tiff", "*.cs"),
)

# 工作区锁：持锁进程把 "<pid>:<owner>:<token>" 写进锁文件，子进程环境里的令牌是 "<锁文件真实路径>:<pid>:<token>"。
LOCK_TOKEN = "LV6_WORKSPACE_LOCK_TOKEN"
REBUILD_COMMAND = "dotnet build lv6-remark.sln -c Release -p:Platform=x64 --no-incremental"


def fail(message):
    sys.exit(f"check-report：{message}")


# ---------------------------------------------------------------------------
# Coverlet 插桩检测（ECMA-335 PE / CLI 元数据）
# ---------------------------------------------------------------------------

TRACKER_NAMESPACE = "Coverlet.Core.Instrumentation.Tracker"
TRACKER_FIELDS = {"HitsArray", "HitsFilePath"}
TRACKER_METHODS = {"RecordHit", "RecordSingleHit", "UnloadModule"}

# 元数据表 0x00–0x2C 的行布局（ECMA-335 §II.22，表号与下标严格对应，包括未使用的 0x07 ParamPtr、
# 0x13 EventPtr、0x16 PropertyPtr 这类间接表）：整数是固定字节数，"s"/"g"/"b" 是字符串、GUID、
# Blob 堆里的索引，("i", 表) 是指向某表的简单索引，("c", 组) 是带标记位的 coded index。
# 定位任何一张表都要先算出它前面所有表的行大小。
TABLE_ROW_LAYOUTS = (
    (2, "s", "g", "g", "g"),                                               # 00 Module
    (("c", "resolution_scope"), "s", "s"),                                 # 01 TypeRef
    (4, "s", "s", ("c", "type_def_or_ref"), ("i", 0x04), ("i", 0x06)),     # 02 TypeDef
    (("i", 0x04),),                                                        # 03 FieldPtr
    (2, "s", "b"),                                                         # 04 Field
    (("i", 0x06),),                                                        # 05 MethodPtr
    (4, 2, 2, "s", "b", ("i", 0x08)),                                      # 06 MethodDef
    (("i", 0x08),),                                                        # 07 ParamPtr
    (2, 2, "s"),                                                           # 08 Param
    (("i", 0x02), ("c", "type_def_or_ref")),                               # 09 InterfaceImpl
    (("c", "member_ref_parent"), "s", "b"),                                # 0A MemberRef
    (1, 1, ("c", "has_constant"), "b"),                                    # 0B Constant
    (("c", "has_custom_attribute"), ("c", "custom_attribute_type"), "b"),  # 0C CustomAttribute
    (("c", "has_field_marshal"), "b"),                                     # 0D FieldMarshal
    (2, ("c", "has_decl_security"), "b"),                                  # 0E DeclSecurity
    (2, 4, ("i", 0x02)),                                                   # 0F ClassLayout
    (4, ("i", 0x04)),                                                      # 10 FieldLayout
    ("b",),                                                                # 11 StandAloneSig
    (("i", 0x02), ("i", 0x14)),                                            # 12 EventMap
    (("i", 0x14),),                                                        # 13 EventPtr
    (2, "s", ("c", "type_def_or_ref")),                                    # 14 Event
    (("i", 0x02), ("i", 0x17)),                                            # 15 PropertyMap
    (("i", 0x17),),                                                        # 16 PropertyPtr
    (2, "s", "b"),                                                         # 17 Property
    (2, ("i", 0x06), ("c", "has_semantics")),                               # 18 MethodSemantics
    (("i", 0x02), ("c", "method_def_or_ref"), ("c", "method_def_or_ref")), # 19 MethodImpl
    ("s",),                                                                # 1A ModuleRef
    ("b",),                                                                # 1B TypeSpec
    (2, ("c", "member_forwarded"), "s", ("i", 0x1A)),                      # 1C ImplMap
    (4, ("i", 0x04)),                                                      # 1D FieldRva
    (4, 4),                                                                # 1E ENCLog
    (4,),                                                                  # 1F ENCMap
    (4, 2, 2, 2, 2, 4, "b", "s", "s"),                                     # 20 Assembly
    (4,),                                                                  # 21 AssemblyProcessor
    (4, 4, 4),                                                             # 22 AssemblyOS
    (2, 2, 2, 2, 4, "b", "s", "s", "b"),                                    # 23 AssemblyRef
    (4, ("i", 0x23)),                                                      # 24 AssemblyRefProcessor
    (4, 4, 4, ("i", 0x23)),                                                # 25 AssemblyRefOS
    (4, "s", "b"),                                                         # 26 File
    (4, 4, "s", "s", ("c", "implementation")),                             # 27 ExportedType
    (4, 4, "s", ("c", "implementation")),                                  # 28 ManifestResource
    (("i", 0x02), ("i", 0x02)),                                            # 29 NestedClass
    (2, 2, ("c", "type_or_method_def"), "s"),                              # 2A GenericParam
    (("c", "method_def_or_ref"), "b"),                                     # 2B MethodSpec
    (("i", 0x2A), ("c", "type_def_or_ref")),                               # 2C GenericParamConstraint
)

# coded index 的标记位数与各标记对应的表（ECMA-335 §II.24.2.6）。
CODED_INDEX_GROUPS = {
    "resolution_scope": (2, (0x00, 0x1A, 0x23, 0x01)),
    "type_def_or_ref": (2, (0x02, 0x01, 0x1B)),
    "member_ref_parent": (3, (0x02, 0x01, 0x1A, 0x06, 0x1B)),
    "has_constant": (2, (0x08, 0x04, 0x17)),
    "has_custom_attribute": (5, (0x06, 0x04, 0x01, 0x02, 0x08, 0x09, 0x0A, 0x00, 0x0E,
                                 0x17, 0x14, 0x11, 0x1A, 0x1B, 0x20, 0x23, 0x26, 0x27,
                                 0x28, 0x2A, 0x2C, 0x2B)),
    "custom_attribute_type": (3, (0x06, 0x0A)),
    "has_field_marshal": (1, (0x04, 0x08)),
    "has_decl_security": (2, (0x02, 0x06, 0x20)),
    "has_semantics": (1, (0x14, 0x17)),
    "method_def_or_ref": (1, (0x06, 0x0A)),
    "member_forwarded": (1, (0x04, 0x06)),
    "implementation": (2, (0x26, 0x23, 0x27)),
    "type_or_method_def": (1, (0x02, 0x06)),
}


def _uint(data, offset, size):
    """小端无符号整数；越界抛 IndexError，由调用方统一处理。"""
    if offset < 0 or offset + size > len(data):
        raise IndexError("读取越界")
    return int.from_bytes(data[offset:offset + size], "little")


def _simple_index(rows, table):
    return 4 if rows.get(table, 0) >= 0x10000 else 2


def _coded_index(rows, group):
    bits, members = CODED_INDEX_GROUPS[group]
    largest = max((rows.get(member, 0) for member in members), default=0)
    return 4 if largest >= 1 << (16 - bits) else 2


def _row_size(layout, rows, widths):
    s, g, b = widths
    total = 0
    for part in layout:
        if isinstance(part, int):
            total += part
        elif part in ("s", "g", "b"):
            total += {"s": s, "g": g, "b": b}[part]
        elif part[0] == "i":
            total += _simple_index(rows, part[1])
        else:
            total += _coded_index(rows, part[1])
    return total


def _metadata_tables(data):
    """解析 PE 里的 CLI 元数据，返回 (堆索引宽度, 各表行数, 各表在文件中的偏移)。

    堆索引宽度是 (字符串堆, GUID 堆, Blob 堆) 各自的字节数。不是带 CLI 头的 PE（例如原生库
    libSkiaSharp.dll）时返回 None；结构残缺时抛 IndexError / ValueError。
    """
    if len(data) < 0x40 or data[:2] != b"MZ":
        return None
    pe = _uint(data, 0x3C, 4)
    if data[pe:pe + 4] != b"PE\0\0":
        return None
    section_count = _uint(data, pe + 6, 2)
    optional = pe + 24
    # PE32 的数据目录在可选头 +96，PE32+ 在 +112；第 15 项（下标 14）是 CLI 头。
    directories = {0x10B: optional + 96, 0x20B: optional + 112}.get(_uint(data, optional, 2))
    if directories is None or _uint(data, directories - 4, 4) < 15:
        return None
    cli_rva = _uint(data, directories + 14 * 8, 4)
    if cli_rva == 0:
        return None
    section_table = optional + _uint(data, pe + 20, 2)

    def file_offset(rva):
        for index in range(section_count):
            section = section_table + index * 40
            address = _uint(data, section + 12, 4)
            size = max(_uint(data, section + 8, 4), _uint(data, section + 16, 4))
            if address <= rva < address + size:
                return rva - address + _uint(data, section + 20, 4)
        raise ValueError("RVA 不在任何节内")

    cli = file_offset(cli_rva)
    metadata = file_offset(_uint(data, cli + 8, 4))
    if _uint(data, metadata, 4) != 0x424A5342:  # "BSJB"
        raise ValueError("不是 CLI 元数据")
    # 元数据根：签名 4、版本 2+2、保留 4、版本串长度 4、版本串（对齐到 4）、Flags 2、Streams 2，
    # 然后是各个流头：Offset 4、Size 4、以 0 结尾并对齐到 4 字节的名称。
    cursor = metadata + 16 + ((_uint(data, metadata + 12, 4) + 3) & ~3)
    stream_count = _uint(data, cursor + 2, 2)
    cursor += 4
    streams = {}
    for _ in range(stream_count):
        offset, size = _uint(data, cursor, 4), _uint(data, cursor + 4, 4)
        cursor += 8
        end = data.index(b"\0", cursor)
        streams[data[cursor:end].decode("ascii")] = (metadata + offset, size)
        cursor += (end - cursor + 4) & ~3
    table = streams.get("#~") or streams.get("#-")
    strings = streams.get("#Strings")
    if table is None or strings is None:
        raise ValueError("元数据缺少表流或字符串堆")
    strings_base, strings_size = strings
    base, table_size = table
    if strings_base < 0 or strings_base + strings_size > len(data):
        raise ValueError("字符串堆越界")
    if base < 0 or base + table_size > len(data):
        raise ValueError("表流越界")
    heap_sizes = data[base + 6]
    valid = _uint(data, base + 8, 8)
    rows = {}
    cursor = base + 24
    for number in range(64):
        if valid >> number & 1:
            rows[number] = _uint(data, cursor, 4)
            cursor += 4
    # #-（未压缩表流）的 HeapSizes 0x40 位表示紧跟在行数数组后还有一个 4 字节 ExtraData（ECMA-335 §II.24.2.6）。
    if heap_sizes & 0x40:
        _uint(data, cursor, 4)
        cursor += 4
    widths = (4 if heap_sizes & 0x01 else 2, 4 if heap_sizes & 0x02 else 2, 4 if heap_sizes & 0x04 else 2)
    s, g, b = widths
    offsets = {}
    for number, layout in enumerate(TABLE_ROW_LAYOUTS):
        if number in rows:
            offsets[number] = cursor
            cursor += rows[number] * _row_size(layout, rows, widths)
    if cursor > base + table_size:
        raise ValueError("表数据超出表流声明长度")
    return (strings_base, strings_size), widths, rows, offsets


def coverlet_marker(data: bytes):
    """判断程序集是否经过 Coverlet 插桩（只看字节，不加载程序集），返回命中依据或 None。

    Coverlet 6.0.4 不会添加对 coverlet.core 的 AssemblyRef，而是直接在被插桩程序集里注入跟踪器类型
    （命名空间 Coverlet.Core.Instrumentation.Tracker，带 HitsArray / HitsFilePath 字段或 RecordHit 等
    方法）。主规则查这个类型；兜底规则查 AssemblyRef 里名为 coverlet.core 的引用。不是 PE、没有 CLI 头
    （如 libSkiaSharp.dll）或元数据残缺时返回 None。
    """
    try:
        tables = _metadata_tables(data)
        if tables is None:
            return None
        (strings_base, strings_size), (s, _, b), rows, offsets = tables
        strings_end = strings_base + strings_size

        def text(heap_index):
            if heap_index < 0 or heap_index >= strings_size:
                raise IndexError("字符串堆索引越界")
            start = strings_base + heap_index
            end = data.find(b"\0", start, strings_end)
            if end == -1:
                raise ValueError("字符串堆缺少结尾空字节")
            return data[start:end].decode("utf-8")

        if 0x02 not in offsets:
            tracker = False
        else:
            field_index = _simple_index(rows, 0x04)
            method_index = _simple_index(rows, 0x06)
            typedef_size = 4 + 2 * s + _coded_index(rows, "type_def_or_ref") + field_index + method_index
            field_size = 2 + s + b
            method_size = 8 + s + b + _simple_index(rows, 0x08)

            def row_offset(table, row, size):
                return offsets[table] + row * size

            tracker = False
            last = rows[0x02] - 1
            for row in range(rows[0x02]):
                base = row_offset(0x02, row, typedef_size)
                if text(_uint(data, base + 4 + s, s)) != TRACKER_NAMESPACE:
                    continue
                # FieldList / MethodList 是 1 起算的行号，范围到下一行的列值减 1 为止，末行到表的末尾。
                column = 4 + 2 * s + _coded_index(rows, "type_def_or_ref")
                method_column = column + field_index
                following = row_offset(0x02, row + 1, typedef_size) if row < last else None
                field_start = _uint(data, base + column, field_index)
                field_end = _uint(data, following + column, field_index) if following is not None else rows.get(0x04, 0) + 1
                method_start = _uint(data, base + method_column, method_index)
                method_end = _uint(data, following + method_column, method_index) if following is not None else rows.get(0x06, 0) + 1
                # FieldPtr / MethodPtr 存在时，TypeDef 的列表先指向间接表，再由间接表指向真正的行。
                fields = set()
                for index in range(field_start - 1, field_end - 1):
                    real = _uint(data, row_offset(0x03, index, field_index), field_index) - 1 if 0x03 in offsets else index
                    fields.add(text(_uint(data, row_offset(0x04, real, field_size) + 2, s)))
                methods = set()
                for index in range(method_start - 1, method_end - 1):
                    real = _uint(data, row_offset(0x05, index, method_index), method_index) - 1 if 0x05 in offsets else index
                    methods.add(text(_uint(data, row_offset(0x06, real, method_size) + 8, s)))
                if TRACKER_FIELDS <= fields or TRACKER_METHODS & methods:
                    tracker = True
                    break
        if tracker:
            return "tracker"
        # 兜底：引用了名为 coverlet.core 的程序集（Name 在 4 个版本字段、Flags 与 PublicKeyOrToken 之后）。
        if 0x23 in offsets:
            size = 12 + 2 * b + 2 * s
            for row in range(rows[0x23]):
                if text(_uint(data, offsets[0x23] + row * size + 12 + b, s)).lower() == "coverlet.core":
                    return "reference"
        return None
    except (IndexError, ValueError, UnicodeDecodeError):
        return None


def is_coverlet_instrumented(data: bytes) -> bool:
    """程序集是否带有 Coverlet 插桩痕迹（跟踪器类型，或对 coverlet.core 的引用）。"""
    return coverlet_marker(data) is not None


def instrumented_label(data: bytes) -> str:
    """发布包核对里标在条目后面的命中依据。"""
    marker = coverlet_marker(data)
    if marker == "tracker":
        return "（含 Coverlet 跟踪器类型）"
    return "（引用 coverlet.core）" if marker == "reference" else ""


# ---------------------------------------------------------------------------
# 测试结果与覆盖率
# ---------------------------------------------------------------------------

def parse(path):
    """解析 XML 文件；文件不存在或不是合法 XML 时直接判失败，而不是抛出调用栈。"""
    try:
        return ET.parse(path).getroot()
    except FileNotFoundError:
        fail(f"{path} 不存在，测试或覆盖率采集可能没有执行")
    except ET.ParseError as error:
        fail(f"{path} 不是合法的 XML：{error}")


def read_counters(path):
    """返回 (套件名, total, executed, passed, failed)；TRX 缺少结果摘要或没有正常结束视为未通过。

    只看计数不够：测试宿主被挂起保险终止或崩溃时，ResultSummary 的 outcome 属性停在 Failed，
    而 Counters 仍是中止前跑完的那部分数字（passed == total 也可能成立），
    单核对计数会把中止当成通过（回归实测）。正常结束的 TRX 带 outcome="Completed"。
    """
    summary = parse(path).find(f"{TRX}ResultSummary")
    if summary is None:
        fail(f"{path} 没有结果摘要，测试可能没有执行")
    outcome = summary.get("outcome")
    if outcome != "Completed":
        fail(f"{path} 本轮没有正常结束（ResultSummary outcome={outcome or '缺失'}），中止或崩溃的结果不能当作通过")
    counters = summary.find(f"{TRX}Counters")
    if counters is None:
        fail(f"{path} 没有结果摘要，测试可能没有执行")
    values = [int(counters.get(name, "0")) for name in ("total", "executed", "passed", "failed")]
    return Path(path).name.removesuffix(".trx"), *values


def command_counts(*paths):
    all_passed = True
    for path in paths:
        name, total, executed, passed, failed = read_counters(path)
        all_passed = all_passed and total > 0 and executed == total and failed == 0 and passed == total
        print(f"{name}：通过 {passed} / {total}（执行 {executed}，失败 {failed}）")
    if not all_passed:
        sys.exit(1)


def command_classes(path, *expected):
    actual = {node.get("className") for node in parse(path).iter(f"{TRX}TestMethod")}
    missing = sorted(set(expected) - actual)
    unregistered = sorted(actual - set(expected))
    for name in missing:
        print(f"清单中的测试类没有匹配到任何测试：{name}")
    for name in unregistered:
        print(f"快检集清单之外的测试类被选中：{name}")
    if missing or unregistered:
        fail("快检集与清单不一致，请同步 build/check.sh 的 fast_classes 与 SMOKE_TESTS.md")
    print(f"快检集核对：{len(actual)} 个测试类与清单一致")


def normalize(package, filename):
    """返回 (程序集, 相对工程目录的文件路径)。"""
    parts = filename.replace("\\", "/").split("/")
    if len(parts) > 1 and parts[0] == PROJECT_DIR.get(package):
        parts = parts[1:]
    return package, "/".join(parts)


def read_coverage(path):
    """{(程序集, 文件): {行号: [命中, 覆盖分支, 有效分支]}}；同一行在多个类型里出现时取最大值。

    Cobertura 里没有任何程序集、或一行数据都没有时判失败：空报告不能当成覆盖率数据，
    否则采集失败也会以「—」蒙混过关。
    """
    lines = {}
    packages = records = 0
    package = None
    try:
        for event, elem in ET.iterparse(path, events=("start", "end")):
            if elem.tag == "package":
                if event == "start":
                    packages += 1
                    package = elem.get("name")
                else:
                    elem.clear()
            elif event == "end" and elem.tag == "class":
                rows = lines.setdefault(normalize(package, elem.get("filename")), {})
                for line in elem.iter("line"):
                    records += 1
                    row = rows.setdefault(int(line.get("number")), [0, 0, 0])
                    row[0] = max(row[0], int(line.get("hits")))
                    condition = CONDITION.search(line.get("condition-coverage", ""))
                    if condition:
                        row[1] = max(row[1], int(condition.group(1)))
                        row[2] = max(row[2], int(condition.group(2)))
                elem.clear()
    except FileNotFoundError:
        fail(f"{path} 不存在，覆盖率采集可能没有执行")
    except ET.ParseError as error:
        fail(f"{path} 不是合法的 XML：{error}")
    if packages == 0 or records == 0:
        fail(f"{path} 没有覆盖率数据（程序集 {packages} 个、行记录 {records} 条）：空报告不能当作覆盖率")
    return lines


def select(lines, package, pattern):
    return [(key, rows) for key, rows in lines.items()
            if key[0] == package and fnmatch.fnmatchcase(key[1], pattern)]


def stats(entries):
    """把 [(文件, {行号: 统计})] 按 (文件, 行号) 合并后汇总：(覆盖行, 有效行, 覆盖分支, 有效分支)。"""
    merged = {}
    for key, rows in entries:
        for number, row in rows.items():
            cell = merged.setdefault((key, number), [0, 0, 0])
            for index in range(3):
                cell[index] = max(cell[index], row[index])
    return (sum(row[0] > 0 for row in merged.values()), len(merged),
            sum(row[1] for row in merged.values()), sum(row[2] for row in merged.values()))


def percent(covered, valid):
    return f"{100 * covered / valid:.2f}% ({covered}/{valid})" if valid else "—"


def cell(value):
    return f"{percent(value[0], value[1])} · 分支 {percent(value[2], value[3])}"


def print_table(title, names, reports, rows):
    print(f"\n{title}\n")
    print("| 范围 | " + " | ".join(names) + " | 合并行覆盖 |")
    print("|---|" + "---|" * (len(names) + 1))
    for label, selector in rows:
        cells = []
        merged = []
        for _, lines in reports:
            entries = selector(lines)
            merged.extend(entries)
            cells.append(cell(stats(entries)) if entries else "—")
        print(f"| {label} | " + " | ".join(cells) + f" | {percent(*stats(merged)[:2])} |")


def command_coverage(*paths):
    reports = [(Path(path).name.removesuffix(".cobertura.xml"), read_coverage(path)) for path in paths]
    names = [name for name, _ in reports]
    packages = sorted({key[0] for _, lines in reports for key in lines})
    print("覆盖率（行 = 覆盖行/有效行；分支 = 覆盖分支/有效分支；合并 = 任一套件覆盖即计的行覆盖）")
    print_table("程序集", names, reports,
                [(f"`{package}`", lambda lines, package=package: select(lines, package, "*"))
                 for package in packages])
    for label in dict.fromkeys(group for group, _, _ in KEY_FILES):
        keys = sorted({key for _, lines in reports for key in lines
                       if any(key[0] == package and fnmatch.fnmatchcase(key[1], pattern)
                              for group, package, pattern in KEY_FILES if group == label)})
        rows = [(f"`{key[1]}`", (lambda lines, key=key: [(key, lines[key])] if key in lines else []))
                for key in keys]
        rows.append(("**小计**", lambda lines, label=label: [entry for group, package, pattern in KEY_FILES
                                                        if group == label for entry in select(lines, package, pattern)]))
        print_table(f"关键文件 · {label}", names, reports, rows)


def command_package(directory):
    archives = sorted(Path(directory).glob("lv6-remark-*.zip"))
    if not archives:
        fail(f"{directory} 内没有 lv6-remark-*.zip")
    offending = []
    for archive in archives:
        try:
            with zipfile.ZipFile(archive) as source:
                names = source.namelist()
        except zipfile.BadZipFile as error:
            fail(f"{archive} 不是合法的 ZIP：{error}")
        print(f"{archive.name}：{len(names)} 个条目")
        offending += [f"{archive.name} → {name}" for name in names
                      if any(text in name.lower() for text in FORBIDDEN)
                      and not (name == "Avalonia.Headless.dll" and archive.name.startswith("lv6-remark-cli-")
                               and "lv6-remark-cli.dll" in names and "lv6-remark-cli.deps.json" in names)]
        # 名称对得上还不够：Coverlet 采集覆盖率时会就地改写程序集，注入跟踪器类型。万一插桩后的模块
        # 混进发布包，光看文件名看不出来，所以再按 CLI 元数据逐个检查程序集内容。
        with zipfile.ZipFile(archive) as source:
            for name in names:
                if name.lower() == "lv6-remark.exe":
                    from single_file import NATIVE_DLLS, read_bundle
                    expected = NATIVE_DLLS | {"lv6-remark.exe", "README.md", "LICENSE", "THIRD_PARTY_NOTICES.md", "运行环境.txt"}
                    if set(names) != expected or len(names) != len(expected):
                        fail(f"{archive.name} 桌面包文件清单不符：{names}")
                    for path, content in read_bundle(source.read(name)).items():
                        if any(text in path.lower() for text in FORBIDDEN) or path.lower().startswith(
                                ("microsoft.codeanalysis", "lv6.remark.staticaudit", "microsoft.build")):
                            offending.append(f"{archive.name} → {name} → {path}")
                        if path.lower().endswith(".dll") and is_coverlet_instrumented(content):
                            offending.append(f"{archive.name} → {name} → {path}{instrumented_label(content)}")
                if name.lower().endswith(".dll"):
                    with source.open(name) as entry:
                        content = entry.read()
                        if is_coverlet_instrumented(content):
                            offending.append(f"{archive.name} → {name}{instrumented_label(content)}")
    if offending:
        fail("发布包含 coverlet、测试程序集或其附属文件，或经过 Coverlet 插桩的程序集：\n  " + "\n  ".join(offending))
    print(f"发布包核对通过：{len(archives)} 个 ZIP 不含 coverlet、测试程序集及其附属文件（.tests.*）与插桩程序集")


def command_clean_modules(*directories):
    """测试输出目录里不能残留 Coverlet 插桩后的模块；发现即退出 1，重新构建即可复原。"""
    offending = []
    scanned = 0
    for directory in directories:
        for path in sorted(Path(directory).glob("*.dll")):
            # Coverlet 自带的文件不算（它们本来就是采集器的一部分）。
            if path.name.lower().startswith("coverlet"):
                continue
            scanned += 1
            content = path.read_bytes()
            if is_coverlet_instrumented(content):
                offending.append(f"{path}{instrumented_label(content)}")
    if offending:
        print("测试输出目录里残留着 Coverlet 插桩后的模块（上一轮覆盖率会话没有正常结束）：", file=sys.stderr)
        for path in offending:
            print(f"    {path}", file=sys.stderr)
        print(f"重新构建后再运行：{REBUILD_COMMAND}", file=sys.stderr)
        sys.exit(1)
    if scanned:
        print(f"插桩残留检查：{scanned} 个程序集均未经过 Coverlet 插桩")


# ---------------------------------------------------------------------------
# 证据发布与工作区锁
# ---------------------------------------------------------------------------

def command_publish(staged_bundle, target_dir):
    """同一文件系统内原子替换发布：旧目录先挪开，新目录改名到位，失败回滚旧证据。"""
    bundle = Path(staged_bundle)
    target = Path(target_dir)
    if not bundle.is_dir() or not any(bundle.iterdir()):
        fail(f"{bundle} 不存在或是空目录，没有可发布的证据")
    target.parent.mkdir(parents=True, exist_ok=True)
    backup = bundle.parent / "previous"
    if os.path.lexists(backup):
        fail(f"{backup} 已存在，拒绝覆盖上一轮的回滚备份")
    moved = False
    critical = {signal.SIGTERM, signal.SIGINT, signal.SIGHUP}
    previous_mask = signal.pthread_sigmask(signal.SIG_BLOCK, critical)
    try:
        if os.path.lexists(target):
            try:
                os.rename(target, backup)
            except OSError as error:
                fail(f"无法挪开旧证据 {target}（旧证据原样保留）：{error}")
            moved = True
        try:
            os.rename(bundle, target)
        except OSError as error:
            if moved:
                try:
                    os.rename(backup, target)
                except OSError as rollback:
                    fail(f"无法把新证据放到 {target}（{error}），旧证据回滚也失败（{rollback}）：旧证据仍在 {backup}")
            fail(f"无法把新证据放到 {target}（旧证据已回滚）：{error}")
    finally:
        signal.pthread_sigmask(signal.SIG_SETMASK, previous_mask)
    if moved:
        try:
            shutil.rmtree(backup)
        except OSError as error:
            print(f"警告：清理旧备份 {backup} 失败（新证据已发布到 {target}）：{error}", file=sys.stderr)
    print(f"已发布：{target}")


def _holder(fd):
    try:
        content = os.pread(fd, 256, 0).decode("utf-8", "replace").strip()
        pid, owner, _ = content.split(":")
        return f"另一轮 {owner}（pid {pid}）" if owner else "另一轮运行"
    except (OSError, ValueError):
        return "另一轮运行"


def _owns_write_lock(pid, fd):
    """检查该进程的实际 FLOCK。无法读取内核记录时返回 None。"""
    st = os.fstat(fd)
    expected = f"{os.major(st.st_dev):02x}:{os.minor(st.st_dev):02x}:{st.st_ino}"
    try:
        for info in Path(f"/proc/{pid}/fdinfo").iterdir():
            try:
                lines = info.read_text(errors="replace").splitlines()
            except FileNotFoundError:
                continue  # 祖先同时关闭了无关描述符
            if any(line.split()[2:] == ["FLOCK", "ADVISORY", "WRITE", str(pid), expected, "0", "EOF"]
                   for line in lines if line.startswith("lock:")):
                return True
    except OSError:
        return None
    return False


def _acquire(lockfile, wait):
    Path(lockfile).parent.mkdir(parents=True, exist_ok=True)
    announced = False
    while True:
        fd = os.open(lockfile, os.O_CREAT | os.O_RDWR | os.O_CLOEXEC, 0o644)
        try:
            fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            # 若重入核验失败，子进程不能排队等待正在等它退出的祖先。
            # 锁文件内容只用于拒绝自等待，绝不据此授予重入。
            recorded = os.pread(fd, 256, 0).split(b":", 1)[0]
            if (recorded.isdigit() and _ancestor(int(recorded))
                    and _owns_write_lock(int(recorded), fd) is not False):
                print(f"[lock] 拒绝等待祖先进程持有的工作区锁 {lockfile}", file=sys.stderr)
                os.close(fd)
                return None
            if not wait:
                print(f"[lock] 工作区锁 {lockfile} 正被{_holder(fd)}持有，本轮不启动", file=sys.stderr)
                os.close(fd)
                return None
            if not announced:
                print(f"[lock] 工作区锁 {lockfile} 正被{_holder(fd)}持有，等待其结束后继续…", file=sys.stderr)
                announced = True
            fcntl.flock(fd, fcntl.LOCK_EX)
        # 拿到锁后核对 inode：锁文件若被删除重建，这个 fd 锁住的是旧文件，重新打开再试。
        try:
            if os.fstat(fd).st_ino == os.stat(lockfile).st_ino:
                return fd
        except FileNotFoundError:
            pass
        os.close(fd)


def _live_pgid_members(pgid):
    """返回仍属于进程组 pgid 且非僵尸（状态不是 Z）的存活进程 PID 列表。"""
    live = []
    for entry in os.listdir("/proc"):
        if not entry.isdigit():
            continue
        try:
            with open(f"/proc/{entry}/stat", "rb") as source:
                stat = source.read()
        except OSError:
            continue
        rparen = stat.rfind(b")")
        if rparen == -1:
            continue
        fields = stat[rparen + 2:].split()
        if len(fields) >= 3 and int(fields[2]) == pgid and fields[0] != b"Z":
            live.append(int(entry))
    return live


def command_lock(*arguments):
    """拿工作区锁后启动子命令（锁描述符不传给子进程），原样返回子命令的退出码。"""
    argv = list(arguments)
    wait = nonblock = False
    owner = lockfile = None
    command = []
    index = 0
    while index < len(argv):
        argument = argv[index]
        if argument == "--nonblock":
            nonblock = True
        elif argument == "--wait":
            wait = True
        elif argument == "--owner":
            index += 1
            if index >= len(argv):
                fail("--owner 缺少取值")
            owner = argv[index]
        elif argument == "--":
            command = argv[index + 1:]
            break
        elif lockfile is None:
            lockfile = argument
        else:
            fail(f"lock：多余的参数 {argument}")
        index += 1
    if lockfile is None or owner not in ("check", "test") or not command or (wait and nonblock):
        usage()
    fd = _acquire(Path(lockfile).resolve(), wait)
    if fd is None:
        sys.exit(1)
    token = secrets.token_hex(16)
    os.ftruncate(fd, 0)
    os.lseek(fd, 0, os.SEEK_SET)
    os.write(fd, f"{os.getpid()}:{owner}:{token}\n".encode())
    environment = dict(os.environ, **{LOCK_TOKEN: f"{os.path.realpath(lockfile)}:{os.getpid()}:{token}"})
    handled = {signal.SIGTERM, signal.SIGINT, signal.SIGHUP}
    child = None
    received_signal = None
    kill_deadline = None

    def forward(signum, _frame):
        nonlocal received_signal, kill_deadline
        received_signal = signum
        if kill_deadline is None:
            kill_deadline = time.monotonic() + 1.0
        if child is not None:
            try:
                os.killpg(child.pid, signum)
            except ProcessLookupError:
                pass

    def prepare_child():
        os.setpgrp()
        signal.pthread_sigmask(signal.SIG_UNBLOCK, handled)

    # 先阻塞并注册信号，再拉起子进程：消除 Popen 与 signal.signal 之间因 SIGTERM 提前退出导致锁释放的竞态窗。
    previous_mask = signal.pthread_sigmask(signal.SIG_BLOCK, handled)
    try:
        for signum in handled:
            signal.signal(signum, forward)
        try:
            child = subprocess.Popen(command, env=environment, close_fds=True, preexec_fn=prepare_child)
        except Exception:
            os.close(fd)
            raise
    finally:
        signal.pthread_sigmask(signal.SIG_SETMASK, previous_mask)
    while True:
        try:
            code = child.wait(timeout=0.05)
            break
        except subprocess.TimeoutExpired:
            if kill_deadline is not None and time.monotonic() >= kill_deadline:
                try:
                    os.killpg(child.pid, signal.SIGKILL)
                except ProcessLookupError:
                    pass
                code = child.wait()
                break
    if received_signal is not None or code < 0:
        # 无论直接子进程还是孙进程忽略 SIGTERM，宽限后强杀进程组并等到无存活非僵尸成员再放锁。
        if kill_deadline is None:
            kill_deadline = time.monotonic() + 1.0
        hard_limit = time.monotonic() + 5.0
        while _live_pgid_members(child.pid):
            now = time.monotonic()
            if now >= kill_deadline:
                try:
                    os.killpg(child.pid, signal.SIGKILL)
                except ProcessLookupError:
                    pass
                if now >= hard_limit:
                    break
            time.sleep(0.05)
    os.close(fd)
    sys.exit(code if code >= 0 else 128 - code)


def _ancestor(pid):
    """pid 是否为当前进程的存活祖先进程（沿 /proc 的 PPID 链向上）。"""
    current = os.getpid()
    while current > 1:
        try:
            with open(f"/proc/{current}/stat", "rb") as source:
                stat = source.read()
        except OSError:
            return False
        # 进程名可能含空格和括号，从最后一个 ')' 之后开始切分字段。
        current = int(stat[stat.rfind(b")") + 2:].split()[1])
        if current == pid:
            return True
    return False


def command_lock_held(lockfile):
    """当前进程是否运行在持有该锁的命令里；四项条件缺一不可，任一不满足即退出 1。"""
    environment = os.environ.get(LOCK_TOKEN, "")
    if environment.count(":") < 2:
        sys.exit(1)
    lockpath, pid_text, token = environment.rsplit(":", 2)
    if lockpath != os.path.realpath(lockfile) or not token:
        sys.exit(1)
    try:
        pid, owner, recorded = Path(lockfile).read_text().strip().split(":")
        pid = int(pid)
    except (OSError, ValueError):
        sys.exit(1)
    pid_text_ok = pid_text.isdigit() and int(pid_text) == pid
    if not (pid_text_ok and recorded == token and owner in ("check", "test")):
        sys.exit(1)
    if not _ancestor(pid):
        sys.exit(1)
    # 先确认存在排他冲突，再读取该祖先的 fdinfo，避免全系统 /proc/locks
    # 在并发锁频繁增删时的跨页快照漏项。必须匹配持有者、设备号、inode 和写锁。
    try:
        probe = os.open(lockfile, os.O_RDWR | os.O_CLOEXEC)
    except OSError:
        sys.exit(1)
    try:
        try:
            fcntl.flock(probe, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            held = _owns_write_lock(pid, probe) is True
        else:
            fcntl.flock(probe, fcntl.LOCK_UN)
            held = False
    finally:
        os.close(probe)
    sys.exit(0 if held else 1)


def usage():
    """参数错误：用法写到标准错误，退出码 2（与 build/*.sh 的参数错误一致）。"""
    sys.stderr.write(__doc__.strip() + "\n")
    sys.exit(2)


def main(argv):
    commands = {"counts": (command_counts, 1), "classes": (command_classes, 2),
                "coverage": (command_coverage, 1), "package": (command_package, 1),
                "clean-modules": (command_clean_modules, 1), "publish": (command_publish, 2),
                "lock": (command_lock, 1), "lock-held": (command_lock_held, 1)}
    if len(argv) < 2 or argv[1] not in commands or len(argv) - 2 < commands[argv[1]][1]:
        usage()
    commands[argv[1]][0](*argv[2:])


if __name__ == "__main__":
    main(sys.argv)
