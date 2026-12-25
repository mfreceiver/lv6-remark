#!/usr/bin/env python3
"""架构边界门禁（D129）。

核查两类边界，依据 ARCHITECTURE.md §1、§5 与 §7：

一、构建期引用闭环。在真实 `dotnet build lv6-remark.sln -c Release -p:Platform=x64 --no-incremental`
里通过全局属性 `-p:CustomAfterDirectoryBuildTargets=tools/Lv6.Remark.StaticAudit/Audit.targets`
挂载构建钩子与 Roslyn 分析器 `Lv6AuditAnalyzer`：CoreCompile 内分析器直接输出心跳 `LV6A000` 与
分层事实 `LV6B001` 到 SARIF v2.1；CoreCompile 之后任务 `ManifestTask` 写出构建回执（`.receipt.json`），
包含每个工程的 `<Csc>` 真实命令行、MSBuild 项与属性，不再做重放编译。

二、C# 分层。`Lv6AuditAnalyzer` 在真实编译期由编译器本体加载，在单次 `CompilationUnit` 动作里
结合 Roslyn 语义模型提取 `Core`／`Hosting`／未分层文件对受看命名空间的全部语义引用、`using` 指令、
`#define`、反射类型全名字符串、跨目录 `partial`、程序集级 `InternalsVisibleTo`、配置抑制与源码级
`LV6*` 抑制。任何工程缺本轮令牌的心跳、树计数或文件哈希对不上，一律按基础设施错误退出 2；
任何对 `LV6*` 的抑制或覆写、任何响应文件（`CompilerResponseFile`、命令行 `@*.rsp` 或仓内手写目录的 `.rsp`
文件——MSBuild 会自动读取仓库根的 `Directory.Build.rsp`）、任何未登记的
`.targets` 或 `.csproj` 一律判硬规则违规退出 1。

硬规则永不进基线，`--write-baseline` 遇到硬规则违规直接拒绝（退出 1，`--force` 也不例外）。
可登记条目只收不放：新增即失败；删除已登记条目同样失败，但显式 `--write-baseline` 可以收缩。
新增反向依赖例外的每一个三元组（文件、方向、符号）与新增跨目录 partial（按含命名空间与泛型元数的
完整 docid）必须先写进 ARCHITECTURE.md §5，否则 `--write-baseline` 拒绝（退出 1，`--force` 也不例外）。

退出码：0 通过；1 违规或基线漂移；2 基础设施问题（dotnet 缺失、还原或构建失败、回执或 SARIF 缺失/
损坏/缺心跳/文件哈希漂移、基线缺失或损坏、命令行错误）。

用法：
  python3 tools/check_boundaries.py                           # 独立运行：先带钩子构建，再核查
  python3 tools/check_boundaries.py --audit-dir <目录>        # 复核模式：直接消费已有回执与 SARIF（check.sh 使用）
  python3 tools/check_boundaries.py build --results-dir <目录> # 供 build/check.sh 第 2 步调用的唯一构建入口
  python3 tools/check_boundaries.py --write-baseline [--force] [--note "Dxxx: 原因"]
  python3 tools/check_boundaries.py --repo <仓库根> --baseline <基线文件>
  python3 tools/check_boundaries.py --keep-audit              # 打印并保留本轮审计目录，便于复核
"""

from __future__ import annotations

import argparse
import codecs
import hashlib
import json
import os
import re
import shutil
import shlex
from dataclasses import dataclass
import subprocess
import tempfile
import sys
import xml.etree.ElementTree as ElementTree
from collections import Counter, defaultdict
from pathlib import Path

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

from static_gate_common import (  # noqa: E402
    AUDIT_TARGETS,
    BuildContext,
    SDK_ANALYZERS,
    validate_configuration_projection,
    _require_object,
    _require_list,
    _require_string,
    _require_int,
    _require_bool,
    _require_string_list,
    EXIT_DRIFT,
    EXIT_INFRA,
    EXIT_OK,
    FACT_ROOT_REL,
    LAYERED_PROJECT,
    PRESENTATION_ROOT_REL,
    PROJECTS,
    PROJECT_NAMES,
    SOLUTION,
    TOOL_DEPS,
    TOOL_DIR,
    TOOL_NAME,
    TOOL_PROJECT,
    TOOL_TFM,
    GateError,
    build_static_audit_tool,
    check_build_log_markers,
    ensure_workspace_lock,
    find_dotnet,
    git_head,
    heartbeat_int,
    heartbeat_json_list,
    load_build_meta,
    raise_build_failure,
    load_receipts,
    manifest_is_sdk_defined,
    manifest_item_path,
    new_audit_dir,
    new_token,
    package_dir_prefixes,
    read_sarif_evidence,
    posix,
    read_json,
    rel_path,
    require_schema,
    require_sha256,
    require_sections,
    observe_compiler_configuration,
    restored_packages,
    restore_if_needed,
    run_audited_solution_build,
    say,
    solution_projects,
    utc_now,
    write_json,
)

BASELINE_SCHEMA = "lv6-remark.boundary-baseline"
BASELINE_VERSION = 8
ARCHITECTURE_DOC = "ARCHITECTURE.md"
DEFAULT_BASELINE = "build/boundary-baseline.json"

# 解决方案里的五个工程：允许的直接项目引用（硬规则，永不进基线）、允许的 Friend 程序集。
PROJECT_RULES = {
    "Lv6.Remark.App": {"projects": {"Lv6.Remark"}, "friends": {"Lv6.Remark.Tests"}},
    "Lv6.Remark": {"projects": {"Lv6.Remark.Tiff"}, "friends": {"Lv6.Remark.Tests", "lv6-remark"}},
    "Lv6.Remark.Tiff": {"projects": set(), "friends": {"Lv6.Remark"}},
    "Lv6.Remark.Tests": {"projects": {"Lv6.Remark.App"}, "friends": set()},
    "Lv6.Remark.Tiff.Tests": {"projects": {"Lv6.Remark.Tiff"}, "friends": set()},
}
SRC_PROJECTS = ("Lv6.Remark.App", "Lv6.Remark", "Lv6.Remark.Tiff")
# `src/` 工程里禁止出现的测试／无头 UI 包（按包名前缀，不区分大小写）。
SRC_FORBIDDEN_PACKAGE_PREFIXES = ("coverlet", "xunit", "microsoft.net.test.sdk", "avalonia.headless")
# `Lv6.Remark.Tiff` 是纯托管库：只允许这一个包。
TIFF_ONLY_PACKAGE = "BitMiracle.LibTiff.NET"
# 唯一豁免的框架引用；其余 FrameworkReference（含 IsImplicitlyDefined="true"）一律判违规。
ALLOWED_FRAMEWORK = "Microsoft.NETCore.App"
# SDK 隐式 using 的固定集合；由 SDK 定义却不在其中的 Using 项同样判违规。
DEFAULT_IMPLICIT_USINGS = frozenset(
    {"System", "System.Collections.Generic", "System.IO", "System.Linq", "System.Net.Http", "System.Threading", "System.Threading.Tasks"}
)
SDK_TRANSITIVE_PROJECT_TARGETS = "Microsoft.PackageDependencyResolution.targets"

# 工具工程：只供静态门禁使用，不进解决方案与发布包。约束全部是硬规则，检查与写模式（含 --force）都不可扩张。
TOOL_ALLOWED_PACKAGES = frozenset({"Microsoft.Build.Framework", "Microsoft.CodeAnalysis.CSharp"})
# 仓内允许存在的 .targets 文件清单（冻结，D129 / ARCHITECTURE.md §7 边界 B1）：新增任何仓内 .targets 一律硬规则违规。
FROZEN_REPO_TARGETS = frozenset(
    {
        AUDIT_TARGETS,
        TOOL_DIR + "/Directory.Build.targets",
    }
)
REPO_SCAN_SKIP_DIRS = frozenset({".git", ".vs", "artifacts", "bin", "obj"})

# `src/Lv6.Remark/` 内部分层：Presentation → Hosting → Core。
LAYER_DIR = {"core": "Core", "hosting": "Hosting", "presentation": "Presentation"}
WATCHED_ROOTS = ("Lv6.Remark.Hosting", "Lv6.Remark.Presentation", "Avalonia")
FORBIDDEN_PREFIXES = {
    "core": ("Lv6.Remark.Hosting", "Lv6.Remark.Presentation", "Avalonia"),
    "hosting": ("Lv6.Remark.Presentation",),
    "unlayered": ("Lv6.Remark.Hosting", "Lv6.Remark.Presentation", "Avalonia"),
}
# 例外允许所在的层：Core 与 Hosting 的反向引用可登记；未分层文件的反向引用属于硬规则。
EXCEPTION_LAYERS = ("core", "hosting")
LAYER_LABEL = {"core": "Core", "hosting": "Hosting", "presentation": "Presentation", "unlayered": "未分层"}
# 冻结的未分层源文件：只收不扩。任何其他未分层文件在检查、普通 --write-baseline 与 --force 下都是硬规则违规。
FROZEN_UNLAYERED_FILES = frozenset(
    {"src/Lv6.Remark/Helpers/SkiaCompat.cs", "src/Lv6.Remark/Localization/Strings.Designer.cs", "src/Lv6.Remark/Properties/AssemblyInfo.cs"}
)

PROJECT_ENTRY_KEYS = (
    "name",
    "project_references",
    "package_references",
    "framework_references",
    "references",
    "assembly_references",
    "linked_sources",
)

# ARCHITECTURE.md §5 例外表的列：「允许符号」逐项列出允许的 using 与精确 Roslyn docid。
SECTION5_COLUMNS = ("#", "位置", "反向引用", "允许符号", "现状")
USING_SYMBOL = "using"

HARD = "硬规则"
NEW = "新增"
STALE = "失效"
CHANGED = "变化"

_CODE_SPAN = re.compile(r"(?<!`)(`+)(?!`)(.+?)(?<!`)\1(?!`)")
_SUPPRESSION_ID = ("project", "file", "kind", "codes", "detail", "scope")
_GUARDED_CONFIG = "抑制配置"
_SOURCE_SUPPRESSION = "源码抑制"


class Finding:
    __slots__ = ("level", "category", "message", "subject", "details")

    def __init__(self, level: str, category: str, message: str, subject: str = "", details: tuple = ()):
        self.level = level
        self.category = category
        self.message = message
        self.subject = subject
        # 写模式准入用的结构化对象：反向依赖是（文件, 方向, 符号），跨目录 partial 是须登记的类型名与部件路径。
        self.details = details

    def __repr__(self) -> str:
        return f"Finding({self.level}, {self.category}, {self.message})"


def forbidden_for(layer: str, target: str) -> str:
    """返回命中该层的禁止前缀；未命中返回空串。"""
    for prefix in FORBIDDEN_PREFIXES.get(layer, ()):
        if target == prefix or target.startswith(prefix + "."):
            return prefix
    return ""


def is_watched(target: str) -> str:
    """目标是否落在受看的上层命名空间（与所在层无关）。"""
    return forbidden_for("core", target)


def matches_prefix(name: str, prefixes) -> str:
    lowered = name.lower()
    for prefix in prefixes:
        if lowered == prefix or lowered.startswith(prefix + "."):
            return prefix
    return ""


def _path_starts(path: str, prefix: str) -> bool:
    prefix = prefix.rstrip("/")
    return path == prefix or path.startswith(prefix + "/")


def _under_bin_obj(relative: str) -> bool:
    return relative == "bin" or relative.startswith("bin/") or relative == "obj" or relative.startswith("obj/")


def _first_segment(path: str, directory: str) -> str:
    if not _path_starts(path, directory) or path == directory.rstrip("/"):
        return ""
    return path[len(directory) + 1 :].split("/", 1)[0]


# ---------------------------------------------------------------- 基线 Schema 校验（只判结构，退出 2）


def _require_string_fields(value, what: str, fields: tuple) -> list:
    """对象数组：每一项都恰好含给定字段，且字段值全是字符串。"""
    for index, item in enumerate(_require_list(value, what)):
        label = f"{what}的第 {index + 1} 项"
        item = _require_object(item, label)
        for field in fields:
            if field not in item:
                raise GateError(f"{label}缺少字段 {field!r}。")
            _require_string(item[field], f"{label}的 {field}")
    return value


def _validate_project_entry(entry, what: str) -> None:
    entry = _require_object(entry, what)
    for key in PROJECT_ENTRY_KEYS:
        if key not in entry:
            raise GateError(f"{what}缺少字段 {key!r}。")
    _require_string(entry["name"], f"{what}的 name")
    for key in ("project_references", "framework_references"):
        _require_string_list(entry[key], f"{what}的 {key}")
    _require_string_fields(entry["package_references"], f"{what}的 package_references", ("include", "version", "private_assets", "aliases"))
    for key, required_fields in (
        ("references", ("include", "hint_path")),
        ("assembly_references", ("path",)),
        ("linked_sources", ("path",)),
    ):
        for index, item in enumerate(_require_list(entry[key], f"{what}的 {key}")):
            label = f"{what}的 {key}的第 {index + 1} 项"
            item = _require_object(item, label)
            for field in required_fields:
                if field not in item:
                    raise GateError(f"{label}缺少必需字段 {field!r}。")
                _require_string(item[field], f"{label}的 {field}")
            for field, value in item.items():
                _require_string(field, f"{label}的字段名")
                _require_string(value, f"{label}的 {field}")


def v7_hash(record):
    header = record["global_config"]
    level = (header["is_global"], header["effective_level"]) if header else None
    key = [record["root"], level, record["sections"], record["opaque_sha256"], sorted(record["projects"])]
    return hashlib.sha256(json.dumps(key, ensure_ascii=False, separators=(",", ":")).encode()).hexdigest()


def validate_config_baseline(data, what, *, version=BASELINE_VERSION):
    validate_configuration_projection(data.get("analyzer_configs"), data.get("diagnostic_policy"), what,
                                      legacy_hash=v7_hash if version == 7 else None)


def validate_baseline(data, what: str = "边界基线", *, version: int = BASELINE_VERSION) -> dict:
    """只做 Schema 校验，全部嵌套字段都核对类型（退出 2）。不检查登记的文件是否存在——那是漂移比对（退出 1）的事。"""
    require_schema(data, BASELINE_SCHEMA, version, what)
    require_sections(data, ("reverse_dependencies", "cross_layer_partials", "unlayered_files"), what)
    for key in ("source", "projects", "tool_projects"):
        if key not in data:
            raise GateError(f"{what}缺少字段 {key!r}。")
    source = _require_object(data["source"], f"{what}的 source")
    for key, value in source.items():
        _require_string(key, f"{what}的 source 的键")
        _require_string(value, f"{what}的 source.{key}")
    for section, label in (("projects", "工程"), ("tool_projects", "工具工程")):
        for path, entry in _require_object(data[section], f"{what}的 {section}").items():
            _validate_project_entry(entry, f"{what}{label} {path}")
    for index, entry in enumerate(_require_list(data["reverse_dependencies"], f"{what}的 reverse_dependencies")):
        label = f"{what}的 reverse_dependencies 第 {index + 1} 条"
        entry = _require_object(entry, label)
        for key in ("id", "file", "from", "to", "targets", "reason"):
            if key not in entry:
                raise GateError(f"{label}缺少字段 {key!r}。")
        if not (isinstance(entry["id"], int) and not isinstance(entry["id"], bool)) and not (
            isinstance(entry["id"], str) and entry["id"].strip()
        ):
            raise GateError(f"{label}的 id 应为整数或非空字符串。")
        for key in ("file", "from", "reason"):
            _require_string(entry[key], f"{label}的 {key}")
        _require_string_list(entry["to"], f"{label}的 to")
        for position, target in enumerate(_require_list(entry["targets"], f"{label}的 targets")):
            slot = f"{label}的 targets 第 {position + 1} 项"
            target = _require_object(target, slot)
            for key in ("target", "using", "symbols"):
                if key not in target:
                    raise GateError(f"{slot}缺少 {key} 字段。")
            _require_string(target["target"], f"{slot}的 target")
            _require_bool(target["using"], f"{slot}的 using")
            _require_string_list(target["symbols"], f"{slot}的 symbols")
    for index, entry in enumerate(_require_list(data["cross_layer_partials"], f"{what}的 cross_layer_partials")):
        label = f"{what}的 cross_layer_partials 第 {index + 1} 条"
        entry = _require_object(entry, label)
        for key in ("id", "namespace", "type", "arity", "parts", "layers"):
            if key not in entry:
                raise GateError(f"{label}缺少字段 {key!r}。")
        for key in ("id", "namespace", "type"):
            _require_string(entry[key], f"{label}的 {key}")
        _require_int(entry["arity"], f"{label}的 arity")
        _require_string_list(entry["parts"], f"{label}的 parts")
        _require_string_list(entry["layers"], f"{label}的 layers")
    _require_string_list(data["unlayered_files"], f"{what}的 unlayered_files")
    if version >= 7:
        validate_config_baseline(data, what, version=version)
    else:
        for path, config in _require_object(data.get("analyzer_configs"), f"{what}的 analyzer_configs").items():
            _require_object(config, f"{what}的 {path}")
            require_sha256(config.get("sha256"), f"{what}的 {path}")
            _require_string_list(config.get("settings"), f"{what}的 {path}.settings")
            if "global_config" in config:
                header = _require_object(config["global_config"], f"{what}的 {path}.global_config")
                for key in ("is_global", "global_level"):
                    if key not in header:
                        raise GateError(f"{what}的 {path}.global_config 缺少 {key}。")
                    if header[key] is not None:
                        _require_string(header[key], f"{what}的 {path}.{key}")
                _require_string_list(header.get("projects"), f"{what}的 {path}.projects")
    validate_source_suppressions(data, what, version=version)
    return data


def validate_suppression_state(data, what, version=BASELINE_VERSION):
    for path, config in _require_object(data.get("analyzer_configs"), f"{what}的 analyzer_configs").items():
        _require_object(config, f"{what}的 {path}")
        require_sha256(config.get("sha256"), f"{what}的 {path}")
        _require_string_list(config.get("settings"), f"{what}的 {path}.settings")
        if "global_config" in config:
            header = _require_object(config["global_config"], f"{what}的 {path}.global_config")
            for key in ("is_global", "global_level"):
                if key not in header:
                    raise GateError(f"{what}的 {path}.global_config 缺少 {key}。")
                if header[key] is not None:
                    _require_string(header[key], f"{what}的 {path}.{key}")
            _require_string_list(header.get("projects"), f"{what}的 {path}.projects")
    validate_source_suppressions(data, what, version=version)


def validate_source_suppressions(data, what, *, version=BASELINE_VERSION):
    for entry in _require_list(data.get("source_suppressions"), f"{what}的 source_suppressions"):
        _require_object(entry, f"{what}的源码抑制")
        _require_int(entry.get("line"), f"{what}的源码抑制行号")
        for key in _SUPPRESSION_ID:
            if key != "scope" or version >= 6:
                _require_string(entry.get(key), f"{what}的源码抑制 {key}")
        if version >= 6 and not entry["scope"]:
            raise GateError(f"{what}的源码抑制 scope 为空。")


def migrate_suppression_baseline(data):
    """显式恢复时保留旧工程图、冻结集和配置。v5 只有文件级标记的作用范围可无歧义地还原。"""
    if not isinstance(data, dict) or type(data.get("version")) is not int:
        return validate_baseline(data)
    version = data["version"]
    if version == 4:
        data = dict(data, version=5, analyzer_configs={}, source_suppressions=[])
    if data["version"] == 5:
        validate_baseline(data, version=5)
        entries = [dict(row, scope="file" if row["kind"] in ("auto_generated", "generated_filename") else "v5:未登记范围")
                   for row in data["source_suppressions"]]
        data = dict(data, version=6, source_suppressions=entries)
    if data["version"] == 6:
        validate_baseline(data, version=6)
        return dict(data, version=BASELINE_VERSION, diagnostic_policy={}, migrated_from=version)
    if version == 7:
        validate_baseline(data, version=7)
        return dict(data, version=BASELINE_VERSION, migrated_from=7)
    return validate_baseline(data)


def check_migration(previous, observed, findings):
    version = previous.get("migrated_from")
    if not version:
        return
    if version == 7:
        for identity, record in observed["analyzer_configs"].items():
            findings.append(Finding(CHANGED, _GUARDED_CONFIG, f"v7 → v8 复核 {identity} 的投影摘要 {record['sha256']}", identity))
    for key in ("projects", "tool_projects", "reverse_dependencies", "cross_layer_partials", "unlayered_files"):
        if previous[key] != observed[key]:
            findings.append(Finding(HARD, "基线迁移", f"v{version} 迁移不能顺带重录 {key}。"))
    if version >= 5:
        fields = _SUPPRESSION_ID if version >= 6 else tuple(k for k in _SUPPRESSION_ID if k != "scope")

        def identities(rows):
            return Counter(tuple(row[k] for k in fields) for row in rows)

        if identities(previous["source_suppressions"]) != identities(observed["source_suppressions"]):
            findings.append(Finding(HARD, "基线迁移", f"v{version} 原源码抑制记录发生变化。"))


def load_baseline(repo, path):
    """返回授权登记和需显式恢复的原因。先验证历史格式，再进入准入判定。"""
    try:
        raw = read_json(path, "边界基线", "请从版本库恢复。")
        baseline = migrate_suppression_baseline(raw)
    except GateError as error:
        return committed_suppression_state(repo, path) or None, str(error)
    if baseline.get("migrated_from"):
        committed = committed_suppression_state(repo, path)
        if committed.get("migrated_from") == baseline["migrated_from"] and committed != baseline:
            raise GateError("历史基线与已提交的登记不符，请先恢复再迁移。")
        return baseline, f"边界基线版本 v{raw['version']} 需要显式迁移。"
    return baseline, ""


def posix_shown(path: Path) -> str:
    return path.as_posix()


# ---------------------------------------------------------------- project.assets.json


def package_analyzer_paths(assets: dict, target_framework: str) -> set[Path]:
    """只信本工程目标框架的还原闭包中，包文件清单明确列出的分析器 DLL。"""
    files = set()
    for _, library in restored_packages(assets, target_framework):
        for asset in library["files"]:
            if asset.startswith("analyzers/") and asset.endswith(".dll"):
                files.update(Path(folder) / library["path"] / asset for folder in assets["packageFolders"])
    return files


def sdk_analyzer_path(path: Path, sdk_root: Path) -> bool:
    if path.is_relative_to(sdk_root) and path.relative_to(sdk_root).as_posix() in SDK_ANALYZERS:
        return True
    packs = sdk_root.parent.parent / "packs/Microsoft.NETCore.App.Ref"
    if not path.is_relative_to(packs):
        return False
    parts = path.relative_to(packs).parts
    return len(parts) >= 4 and parts[1:3] == ("analyzers", "dotnet")


def direct_package_versions(assets: dict, target_framework: str) -> dict:
    versions: dict[str, str] = {}
    frameworks = assets.get("project", {}).get("frameworks", {})
    for framework, info in frameworks.items():
        if framework != target_framework or not isinstance(info, dict):
            continue
        for package_id, dependency in info.get("dependencies", {}).items():
            if not isinstance(dependency, dict):
                continue
            # 资产文件里的版本形如 "[12.1.0, )"（中央包管理）；取精确版本供基线记录与迁移审计。
            version = str(dependency.get("version") or "").strip("[]() ").split(",")[0].strip()
            versions[str(package_id)] = version or str(dependency.get("version") or "")
    return versions


# ---------------------------------------------------------------- 观测：构建期清单


def project_name_of_csproj(path: str) -> str:
    for name, project_path in PROJECTS.items():
        if path == project_path:
            return name
    return ""


def closure_of(name: str) -> set[str]:
    """允许直接引用 DAG 的传递闭包（含自身）。"""
    seen: set[str] = set()
    pending = [name]
    while pending:
        current = pending.pop()
        if current in seen:
            continue
        seen.add(current)
        pending.extend(PROJECT_RULES.get(current, {}).get("projects", ()))
    return seen


def _defining_path(entry: dict) -> str:
    return str(entry.get("metadata", {}).get("DefiningProjectFullPath") or entry.get("defining_project") or "")


def _package_prefix_of(path: str, prefixes: list[str]) -> str:
    for prefix in prefixes:
        if path.startswith(prefix):
            return prefix
    return ""


def manifest_reference_is_generated(repo: Path, entry: dict) -> bool:
    """Reference 项是否由 SDK 在构建期生成（ResolvePackageAssets 登记的包资产、ResolveTargetingPackAssets 登记的框架程序集）：
    带 ExternallyResolved=true 与 NuGetPackageId，且是仓库之外的现存文件。用户声明的 <Reference> 不满足，
    哪怕 HintPath 能解析到同一个 DLL。"""
    metadata = entry.get("metadata", {})
    include = str(entry.get("include") or "").replace("\\", "/")
    if str(metadata.get("ExternallyResolved") or "").strip().lower() != "true" or not metadata.get("NuGetPackageId"):
        return False
    if not include.startswith("/") or _path_starts(include, repo.resolve().as_posix()):
        return False
    return os.path.isfile(include)


def observe_projects(repo: Path, manifests: dict, frozen_unlayered: frozenset, findings: list, *, assets_by_name) -> dict:
    """逐工程核查构建期最终项，同时产出基线观测值。frozen_unlayered 是冻结的未分层文件集合（只收不扩）。"""
    observed: dict = {}
    for name in PROJECT_NAMES:
        manifest = manifests[name]
        project = manifest["project"]
        items = manifest["items"]
        directory = project["directory"]
        intermediate = project["intermediate_output_path"]
        rules = PROJECT_RULES[name]
        closure = closure_of(name)
        assets = assets_by_name[name]
        package_prefixes = package_dir_prefixes(assets)
        versions = direct_package_versions(assets, project["target_framework"])

        # --- 项目引用：只有 SDK 的 PackageDependencyResolution.targets 定义的才算传递引用。
        direct: set[str] = set()
        for entry in items["ProjectReference"]:
            target_path = manifest_item_path(repo, entry)
            target_name = project_name_of_csproj(target_path)
            defining = _defining_path(entry)
            sdk_transitive = defining.endswith("/" + SDK_TRANSITIVE_PROJECT_TARGETS) and manifest_is_sdk_defined(repo, manifest, entry)
            if not target_name:
                findings.append(Finding(HARD, "项目引用", f"{name}：引用了未登记的工程 {target_path}"))
            elif sdk_transitive and target_name in closure:
                continue
            else:
                direct.add(target_name)
        for target in sorted(direct - rules["projects"]):
            allowed = ", ".join(sorted(rules["projects"])) or "无"
            findings.append(Finding(HARD, "项目引用", f"{name} → {target}：不在允许的直接引用内（允许：{allowed}）"))
        # 传递项目引用单独核对：每一项都必须由 SDK 的 PackageDependencyResolution.targets 引入，且落在允许闭包内。
        for entry in items["_TransitiveProjectReferences"]:
            target_path = manifest_item_path(repo, entry)
            target_name = project_name_of_csproj(target_path)
            defining = _defining_path(entry)
            sdk_transitive = defining.endswith("/" + SDK_TRANSITIVE_PROJECT_TARGETS) and manifest_is_sdk_defined(repo, manifest, entry)
            if not target_name or target_name not in closure or not sdk_transitive:
                findings.append(
                    Finding(
                        HARD,
                        "项目引用",
                        f"{name}：_TransitiveProjectReferences 里出现不允许的传递项目引用 {target_path or entry.get('include')}"
                        f"（只接受由 SDK 的 {SDK_TRANSITIVE_PROJECT_TARGETS} 引入、且在允许闭包内的传递引用）",
                    )
                )
        for entry in items["_ResolvedProjectReferencePaths"]:
            metadata = entry.get("metadata", {})
            source = str(metadata.get("MSBuildSourceProjectFile") or "")
            source_name = project_name_of_csproj(rel_path(repo, source)) if source else ""
            if source_name not in closure:
                findings.append(Finding(HARD, "项目引用", f"{name}：项目引用解析结果含允许闭包之外的工程 {source or entry.get('include')}"))

        # --- 包引用：最终声明项。
        packages = []
        for entry in items["PackageReference"]:
            include = str(entry.get("include") or "")
            metadata = entry.get("metadata", {})
            packages.append(
                {
                    "include": include,
                    "version": versions.get(include, str(metadata.get("Version") or "")),
                    "private_assets": str(metadata.get("PrivateAssets") or ""),
                    "aliases": str(metadata.get("Aliases") or ""),
                }
            )
        packages.sort(key=lambda item: item["include"].lower())
        for item in packages:
            include = item["include"]
            if name == "Lv6.Remark.Tiff" and include != TIFF_ONLY_PACKAGE:
                findings.append(Finding(HARD, "包引用", f"{name} → {include}：纯托管库只允许 {TIFF_ONLY_PACKAGE}"))
            if name in SRC_PROJECTS and matches_prefix(include, SRC_FORBIDDEN_PACKAGE_PREFIXES):
                findings.append(Finding(HARD, "包引用", f"{name} → {include}：src/ 工程禁止测试／无头 UI 包"))
            if item["aliases"]:
                findings.append(Finding(HARD, "包引用", f"{name} → {include}：不允许 extern 别名（Aliases={item['aliases']}）"))

        # --- 框架引用：只豁免 SDK 定义的 Microsoft.NETCore.App。
        frameworks = sorted({str(entry.get("include") or "") for entry in items["FrameworkReference"]})
        for entry in items["FrameworkReference"]:
            include = str(entry.get("include") or "")
            if include != ALLOWED_FRAMEWORK or not manifest_is_sdk_defined(repo, manifest, entry):
                findings.append(Finding(HARD, "框架引用", f"{name} → {include}：除 SDK 定义的 {ALLOWED_FRAMEWORK} 外不允许其他 FrameworkReference"))

        # --- 显式 Reference：登记，新增即失败。ResolvePackageAssets 与 ResolveTargetingPackAssets 生成的 Reference 项带
        # ExternallyResolved=true 与 NuGetPackageId，且文件在仓库之外；用户声明的不带。不能用定义工程区分：_HandlePackageFileConflicts
        # 会把全部 Reference 项移除再重加，定义工程一律指向 SDK 的 Microsoft.NET.ConflictResolution.targets。
        references = sorted(
            {
                (str(entry.get("include") or ""), str(entry.get("metadata", {}).get("HintPath") or ""))
                for entry in items["Reference"]
                if not manifest_reference_is_generated(repo, entry)
            }
        )

        # --- Using：SDK 隐式集合之外一律硬规则。
        for entry in items["Using"]:
            include = str(entry.get("include") or "")
            if include not in DEFAULT_IMPLICIT_USINGS or not manifest_is_sdk_defined(repo, manifest, entry):
                findings.append(Finding(HARD, "MSBuild Using", f"{name}：非 SDK 隐式集合的全局 using 项 <Using Include=\"{include}\" />"))

        # --- InternalsVisibleTo：MSBuild 项只允许既定 Friend（源码属性在 Roslyn 事实里核查）。
        for entry in items["InternalsVisibleTo"]:
            target = str(entry.get("include") or "")
            if target not in rules["friends"]:
                allowed = ", ".join(sorted(rules["friends"])) or "无"
                findings.append(Finding(HARD, "InternalsVisibleTo", f"{name} → {target}：不在允许的 Friend 程序集内（允许：{allowed}）"))

        # --- Compile：交给编译器的每个源文件都必须可溯源。
        linked_sources: list[dict] = []
        for entry in items["Compile"]:
            path = manifest_item_path(repo, entry)
            in_intermediate = _path_starts(path, intermediate)
            if in_intermediate and (manifest_is_sdk_defined(repo, manifest, entry) or _package_prefix_of(_defining_path(entry), package_prefixes)):
                continue  # SDK 或资产闭包内的包生成到中间目录的文件
            package_prefix = _package_prefix_of(path, package_prefixes)
            if package_prefix:
                continue  # 资产闭包内的包自带的源文件
            first = _first_segment(path, directory)
            if name == LAYERED_PROJECT:
                if first in LAYER_DIR.values():
                    continue  # 分层目录里的用户源文件
                if path in frozen_unlayered:
                    continue  # 冻结的未分层文件（只收不扩）
                findings.append(Finding(HARD, "Compile", f"{name}：非分层且非 SDK 生成的编译项 {path}（{_defining_path(entry)}）", path))
                continue
            if first and not _under_bin_obj(path[len(directory) + 1 :]):
                continue  # 工程目录下的用户源文件
            if first:
                findings.append(Finding(HARD, "Compile", f"{name}：bin/obj 下的非生成编译项 {path}"))
                continue
            linked_sources.append({"path": path, "include": str(entry.get("include") or "")})
        linked_sources.sort(key=lambda item: item["path"])

        # --- 分析器：只接受 SDK 自带、资产闭包内包提供，或本轮 Audit.targets 挂载的本分析器程序集。
        own_analyzer = str(manifest.get("analyzer_assembly") or "")
        package_analyzers = package_analyzer_paths(assets, project["target_framework"])
        sdk_root = Path(project["sdk_root"]).resolve()
        for entry in items["Analyzer"]:
            path = manifest_item_path(repo, entry)
            if own_analyzer and path == own_analyzer:
                continue
            assembly = (repo / path).resolve()
            if sdk_analyzer_path(assembly, sdk_root) or assembly in package_analyzers:
                continue
            findings.append(Finding(HARD, "分析器", f"{name}：不可溯源的分析器程序集 {path}"))

        # --- 传给 csc 的引用程序集：框架、允许的项目闭包、资产闭包内的包，或基线显式登记。
        assembly_references: list[dict] = []
        # 未允许框架的引用程序集动辄上百个：按框架归并，每个框架只报一条并给出数量与首例。
        foreign_frameworks: dict[str, list[str]] = {}
        for entry in items["ReferencePathWithRefAssemblies"]:
            metadata = entry.get("metadata", {})
            path = manifest_item_path(repo, entry)
            if metadata.get("ReferenceSourceTarget") == "ProjectReference":
                source_name = project_name_of_csproj(rel_path(repo, str(metadata.get("MSBuildSourceProjectFile") or "")))
                if source_name not in closure:
                    findings.append(Finding(HARD, "引用程序集", f"{name}：{path} 来自允许闭包之外的项目 {metadata.get('MSBuildSourceProjectFile')}"))
                continue
            framework = str(metadata.get("FrameworkReferenceName") or "")
            if framework == ALLOWED_FRAMEWORK:
                continue
            if framework:
                foreign_frameworks.setdefault(framework, []).append(path)
                continue
            if _package_prefix_of(path, package_prefixes):
                continue
            assembly_references.append({"path": path, "package_id": str(metadata.get("NuGetPackageId") or "")})

        for framework, paths in sorted(foreign_frameworks.items()):
            findings.append(
                Finding(HARD, "引用程序集", f"{name}：{len(paths)} 个引用程序集来自未允许的框架 {framework}，首例 {paths[0]}", paths[0])
            )

        observed[project["path"]] = {
            "name": name,
            "project_references": sorted(direct),
            "package_references": packages,
            "framework_references": frameworks,
            "references": [{"include": include, "hint_path": hint} for include, hint in references],
            "assembly_references": sorted(assembly_references, key=lambda item: item["path"]),
            "linked_sources": linked_sources,
        }
    return observed


def observe_tool(repo: Path, tool_receipt: dict, findings: list, *, context, assets) -> dict:
    """工具工程核查（R3′②）：直接消费本轮工具构建的真实回执与输出 .deps.json，不再单独调 dotnet msbuild -getItem。
    零项目引用、仅两个工具专用包、不引用 src/ 与 tests/、无显式 Reference 或非默认全局 using。约束全是硬规则。
    """
    project = tool_receipt["project"]
    items = tool_receipt["items"]
    intermediate = str(project.get("intermediate_output_path") or "").rstrip("/")
    versions = direct_package_versions(assets, TOOL_TFM)

    for entry in items.get("ProjectReference") or []:
        findings.append(Finding(HARD, "工具工程", f"{TOOL_NAME}：不允许项目引用 {entry.get('include')}"))
    for entry in items.get("_TransitiveProjectReferences") or []:
        findings.append(Finding(HARD, "工具工程", f"{TOOL_NAME}：不允许传递项目引用 {entry.get('include')}"))
    for entry in items.get("_ResolvedProjectReferencePaths") or []:
        findings.append(Finding(HARD, "工具工程", f"{TOOL_NAME}：不允许已解析项目引用 {manifest_item_path(repo, entry)}"))

    packages = sorted(
        {
            str(entry.get("include") or "")
            for entry in items.get("PackageReference") or []
            if str(entry.get("include") or "") and not manifest_is_sdk_defined(repo, tool_receipt, entry)
        }
    )
    for package in packages:
        if package not in TOOL_ALLOWED_PACKAGES:
            findings.append(Finding(HARD, "工具工程", f"{TOOL_NAME} → {package}：只允许 {', '.join(sorted(TOOL_ALLOWED_PACKAGES))}"))
    for package in sorted(TOOL_ALLOWED_PACKAGES - set(packages)):
        findings.append(Finding(HARD, "工具工程", f"{TOOL_NAME}：缺少必需的包 {package}"))

    frameworks = sorted({str(entry.get("include") or "") for entry in items.get("FrameworkReference") or [] if entry.get("include")})
    for framework in frameworks:
        if framework != ALLOWED_FRAMEWORK:
            findings.append(Finding(HARD, "工具工程", f"{TOOL_NAME} → {framework}：不允许的框架引用"))

    for entry in items.get("Reference") or []:
        if manifest_reference_is_generated(repo, entry):
            continue
        findings.append(Finding(HARD, "工具工程", f"{TOOL_NAME}：不允许显式 Reference {entry.get('include')}"))

    for entry in items.get("Using") or []:
        include = str(entry.get("include") or "")
        if not manifest_is_sdk_defined(repo, tool_receipt, entry) or include not in DEFAULT_IMPLICIT_USINGS:
            findings.append(Finding(HARD, "工具工程", f"{TOOL_NAME}：不允许全局 using 项 {include}"))

    for entry in items.get("InternalsVisibleTo") or []:
        findings.append(Finding(HARD, "工具工程", f"{TOOL_NAME}：不允许 InternalsVisibleTo {entry.get('include')}"))

    for entry in items.get("Compile") or []:
        relative = manifest_item_path(repo, entry)
        if intermediate and _path_starts(relative, intermediate):
            continue
        if not _path_starts(relative, TOOL_DIR) or _under_bin_obj(relative[len(TOOL_DIR) + 1 :]):
            findings.append(Finding(HARD, "工具工程", f"{TOOL_NAME}：编译项 {relative} 不在 {TOOL_DIR}/ 源码目录内"))

    # 交叉核对 .deps.json：防止目标在编译后或通过非 PackageReference 途径引入仓内项目。
    deps_path = context.tool_output(repo) / Path(TOOL_DEPS).name
    deps = read_json(deps_path, f"工具工程的 {deps_path}", "请重新采集审计证据。")
    if not isinstance(deps, dict) or not isinstance(deps.get("libraries"), dict) or not isinstance(deps.get("targets"), dict):
        raise GateError(f"工具工程的 {deps_path} 结构不符。")
    for lib_id, info in deps["libraries"].items():
        if not isinstance(info, dict):
            continue
        lib_name = lib_id.split("/", 1)[0]
        if info.get("type") == "project" and lib_name != TOOL_NAME:
            findings.append(Finding(HARD, "工具工程", f"{TOOL_NAME} 的 deps.json 出现仓内项目依赖 {lib_id}"))
    for target_entry in deps["targets"].values():
        if not isinstance(target_entry, dict):
            continue
        for key, info in target_entry.items():
            if not key.startswith(TOOL_NAME + "/") or not isinstance(info, dict):
                continue
            for dep_name in (info.get("dependencies") or {}):
                if dep_name not in TOOL_ALLOWED_PACKAGES and dep_name != "NETStandard.Library":
                    findings.append(Finding(HARD, "工具工程", f"{TOOL_NAME} 的 deps.json 直接依赖了未允许的项 {dep_name}"))

    return {
        TOOL_PROJECT: {
            "name": TOOL_NAME,
            "project_references": [],
            "package_references": [{"include": package, "version": versions.get(package, ""), "private_assets": "", "aliases": ""} for package in packages],
            "framework_references": frameworks,
            "references": [],
            "assembly_references": [],
            "linked_sources": [],
        }
    }


def _iter_repo_files_by_suffix(repo: Path, suffix: str, *, ignore_case: bool = False) -> list[str]:
    found: list[str] = []
    for root, dirs, files in os.walk(repo):
        dirs[:] = sorted(d for d in dirs if d not in REPO_SCAN_SKIP_DIRS)
        for name in sorted(files):
            if (name.casefold() if ignore_case else name).endswith(suffix):
                found.append(rel_path(repo, Path(root) / name))
    return sorted(found)


def reject_response_files(repo: Path) -> None:
    files = _iter_repo_files_by_suffix(repo, ".rsp", ignore_case=True)
    if files:
        detail = "\n".join(f"[硬规则·响应文件] 仓内出现响应文件 {path}" for path in files)
        raise GateError(detail, exit_code=EXIT_DRIFT)


def check_repository_shape(repo: Path, findings: list) -> None:
    """解决方案只含五个既有工程；全仓每个 csproj 都已登记；仓内 .targets 文件清单冻结；仓内不得有响应文件；工具隔离文件必须在。"""
    registered = set(PROJECTS.values())
    in_solution = solution_projects(repo)
    for path in sorted(in_solution - registered - {TOOL_PROJECT}):
        findings.append(Finding(HARD, "工程登记", f"解决方案里出现未登记的工程 {path}"))
    for path in sorted(registered - in_solution):
        findings.append(Finding(HARD, "工程登记", f"解决方案缺少既有工程 {path}"))
    if TOOL_PROJECT in in_solution:
        findings.append(Finding(HARD, "工程登记", f"工具工程 {TOOL_PROJECT} 不得加入 {SOLUTION}"))
    for relative in _iter_repo_files_by_suffix(repo, ".csproj"):
        if relative not in registered and relative != TOOL_PROJECT:
            findings.append(Finding(HARD, "工程登记", f"仓内出现未登记的工程文件 {relative}"))
    for relative in _iter_repo_files_by_suffix(repo, ".targets"):
        if relative not in FROZEN_REPO_TARGETS:
            findings.append(
                Finding(
                    HARD,
                    "仓内构建目标",
                    f"仓内出现冻结清单之外的 .targets 文件 {relative}（仅允许 {', '.join(sorted(FROZEN_REPO_TARGETS))}）",
                    relative,
                )
            )
    isolation = repo / TOOL_DIR / "Directory.Build.targets"
    if not isolation.is_file():
        findings.append(Finding(HARD, "工具工程", f"{TOOL_DIR}/Directory.Build.targets 缺失：工具工程将失去与仓根 Directory.Build.targets 的隔离"))
    else:
        try:
            root = ElementTree.parse(isolation).getroot()
        except ElementTree.ParseError as error:
            root = None
            findings.append(Finding(HARD, "工具工程", f"{TOOL_DIR}/Directory.Build.targets 不是合法 XML（{error}）"))
        if root is not None and (root.tag.rsplit("}", 1)[-1] != "Project" or len(root) != 0):
            findings.append(Finding(HARD, "工具工程", f"{TOOL_DIR}/Directory.Build.targets 必须为空（<Project> 无子元素）：它只用于隔离仓根与夹具的 Directory.Build.targets"))


# ---------------------------------------------------------------- ARCHITECTURE.md §5


def architecture_section5(repo: Path) -> str:
    """ARCHITECTURE.md §5 正文；找不到时返回空串。"""
    path = repo / ARCHITECTURE_DOC
    if not path.is_file():
        return ""
    lines = path.read_text(encoding="utf-8").splitlines()
    start = -1
    end = len(lines)
    for index, line in enumerate(lines):
        if line.startswith("## 5."):
            start = index
        elif start >= 0 and line.startswith("## "):
            end = index
            break
    return "\n".join(lines[start:end]) if start >= 0 else ""


def _table_cells(line: str) -> list[str]:
    return [cell.strip() for cell in line.strip().strip("|").split("|")]


def code_spans(text: str) -> list[str]:
    """等长的反引号串才闭合代码段，保留 docid 内的泛型元数。"""
    return [match[2].strip() for match in _CODE_SPAN.finditer(text)]


def parse_section5(section: str) -> tuple[dict | None, set[str], str]:
    """解析 ARCHITECTURE.md §5 的例外表与跨目录 partial 段落。

    返回（(文件, 方向) → 允许符号集合, partial 段落里登记的类型名与部件路径, 格式错误说明）。
    表格缺失或格式非法时第一项为 None、第三项说明原因。每行只写一个文件与一个方向，
    「允许符号」逐项列出 `using` 或精确 Roslyn docid。
    """
    allowed: dict[tuple[str, str], set[str]] = {}
    partial_names: set[str] = set()
    lines = section.splitlines()
    header = next((index for index, line in enumerate(lines) if line.lstrip().startswith("|") and _table_cells(line) == list(SECTION5_COLUMNS)), None)
    if header is None:
        return None, partial_names, "§5 找不到表头为「# | 位置 | 反向引用 | 允许符号 | 现状」的例外表"
    if header + 1 >= len(lines) or not re.fullmatch(r"\|(\s*:?-{3,}:?\s*\|)+", lines[header + 1].strip()):
        return None, partial_names, "§5 例外表缺少分隔行"
    row = header + 2
    while row < len(lines) and lines[row].lstrip().startswith("|"):
        cells = _table_cells(lines[row])
        number = row - header - 1
        if len(cells) != len(SECTION5_COLUMNS):
            return None, partial_names, f"§5 例外表第 {number} 行应有 {len(SECTION5_COLUMNS)} 列，实际 {len(cells)} 列"
        paths, directions, symbols = (code_spans(cell) for cell in cells[1:4])
        if len(paths) != 1:
            return None, partial_names, f"§5 例外表第 {number} 行的「位置」须恰好给出一个反引号包裹的仓库相对路径"
        if len(directions) != 1:
            return None, partial_names, f"§5 例外表第 {number} 行的「反向引用」须恰好给出一个反引号包裹的完整命名空间（多个方向拆成多行）"
        if not symbols or any(not symbol for symbol in symbols):
            return None, partial_names, f"§5 例外表第 {number} 行的「允许符号」须逐项用反引号列出 `using` 或精确 docid"
        allowed[(paths[0].strip(), directions[0].strip())] = set(symbols)
        row += 1
    if not allowed:
        return None, partial_names, "§5 例外表没有数据行"
    # 表格之外提到 partial 的行：反引号里的类型名与部件路径视为已登记。
    for index, line in enumerate(lines):
        if header <= index < row or "partial" not in line.lower():
            continue
        partial_names.update(code_spans(line))
    return allowed, partial_names, ""


# ---------------------------------------------------------------- 观测：SARIF 事实与编译器输入


def _layer_of(relative: str) -> str:
    """按路径把 src/Lv6.Remark/ 下的源文件归层；唯一事实源在 Python，分析器不裁层。"""
    prefix = FACT_ROOT_REL + "/"
    if not relative.startswith(prefix):
        return ""
    rest = relative[len(prefix) :]
    if "/" not in rest:
        return "unlayered"
    head = rest.split("/", 1)[0]
    for key, folder in LAYER_DIR.items():
        if head == folder:
            return key
    return "unlayered"


def _is_obj_or_bin(relative: str) -> bool:
    return bool({"bin", "obj"} & set(relative.split("/")))


def compare_suppressions(old: dict, current: dict, configuration, findings: list) -> None:
    for subject, message in configuration.differences(old.get("analyzer_configs", {}), old.get("diagnostic_policy", {})):
        findings.append(Finding(CHANGED, _GUARDED_CONFIG, message, subject))

    compare_source_suppressions(old, current, findings)


def compare_source_suppressions(old, current, findings):
    def locations(entries):
        grouped = defaultdict(list)
        for entry in entries:
            grouped[tuple(entry[key] for key in _SUPPRESSION_ID)].append(entry["line"])
        return grouped

    previous = locations(old.get("source_suppressions", []))
    observed = locations(current["source_suppressions"])
    for level, rows, other in ((NEW, observed, previous), (STALE, previous, observed)):
        for key, lines in sorted(rows.items()):
            registered = other.get(key, [])
            count = len(lines) - len(registered)
            if count > 0:
                project, path, kind, codes, detail, scope = key
                line = min(Counter(lines) - Counter(registered))
                findings.append(Finding(level, _SOURCE_SUPPRESSION,
                    f"{project} {path}:{line} {kind} {codes} {detail} 范围 {scope}（{count} 条）", path))


def committed_suppression_state(repo: Path, path: Path) -> dict:
    """损坏或缺失基线的恢复路径仍需审核新增抑制。有已提交的登记时沿用，首次登记从空集合开始。"""
    relative = rel_path(repo, path)
    if not (repo / ".git").exists() or Path(relative).is_absolute():
        return {}
    result = subprocess.run(["git", "show", f"HEAD:{relative}"], cwd=repo, capture_output=True, check=False)
    if result.returncode:
        return {}
    try:
        return migrate_suppression_baseline(json.loads(result.stdout)) or {}
    except (ValueError, GateError):
        return {}


def registered_decision(repo: Path, note: str) -> bool:
    match = re.fullmatch(r"(D[1-9]\d*):\s*(\S[^\r\n]*)", note.strip())
    if not match:
        return False
    path = repo / "DECISIONS.md"
    if not path.is_file():
        return False
    decisions = path.read_text(encoding="utf-8")
    return re.search(rf"^## {match[1]}(?=\s|$)", decisions, re.MULTILINE) is not None


def _repo_relative_from_fact(repo: Path, raw_path: str) -> str:
    if not raw_path:
        return ""
    return rel_path(repo, raw_path)


def observe_compiler_inputs(repo: Path, audit_dir: Path, manifests: dict, tool_receipt: dict, findings: list, *, context):
    configuration = observe_compiler_configuration(repo, audit_dir, {**manifests, TOOL_NAME: tool_receipt}, context=context)
    findings.extend(Finding(HARD, "编译器输入", message) for message in configuration.violations)
    for name in PROJECT_NAMES:
        items = manifests[name]["items"]
        parsed = configuration.commands[name]
        manifest_sources = {manifest_item_path(repo, entry) for entry in items.get("Compile") or []}
        manifest_refs = {manifest_item_path(repo, entry) for entry in items.get("ReferencePathWithRefAssemblies") or []}
        manifest_analyzers = {manifest_item_path(repo, entry) for entry in items.get("Analyzer") or []}
        for extra in sorted(parsed["sources"] - manifest_sources):
            findings.append(Finding(HARD, "编译器输入", f"{name}：命令行编译了清单之外的源文件：{extra}", name))
        for missing in sorted(manifest_sources - parsed["sources"]):
            findings.append(Finding(HARD, "编译器输入", f"{name}：清单里的源文件没有交给编译器：{missing}", name))
        for extra in sorted(parsed["references"] - manifest_refs):
            findings.append(Finding(HARD, "编译器输入", f"{name}：命令行引用了清单之外的程序集：{extra}", name))
        for extra in sorted(parsed["analyzers"] - manifest_analyzers):
            findings.append(Finding(HARD, "编译器输入", f"{name}：命令行加载了清单之外的分析器：{extra}", name))
    return configuration


def analyzer_config_state(configuration):
    """返回经共享观察器验证的配置与逐工程策略。"""
    return configuration.configs, configuration.diagnostic_policy


def source_sha256(path: Path) -> str:
    """与 Roslyn 的 SourceText.ToString() 一致，按去 BOM 的 UTF-8 文本计算摘要。"""
    data = path.read_bytes()
    for bom, encoding in ((codecs.BOM_UTF32_LE, "utf-32"), (codecs.BOM_UTF32_BE, "utf-32"),
                          (codecs.BOM_UTF16_LE, "utf-16"), (codecs.BOM_UTF16_BE, "utf-16")):
        if data.startswith(bom):
            data = data.decode(encoding).encode("utf-8")
            break
    else:
        data = data.removeprefix(codecs.BOM_UTF8)
    return hashlib.sha256(data).hexdigest()


def load_sarif_facts(repo: Path, audit_dir: Path, manifests: dict, nonce: str, findings: list) -> dict:
    return read_audit_facts(repo, audit_dir, manifests, nonce, findings)


def read_audit_facts(repo: Path, audit_dir: Path, manifests: dict, nonce: str, findings: list, on_sarif=None) -> dict:
    """读取全部 5 个工程的 SARIF v2.1，校验心跳、树计数、手写源文件哈希完整性（缺失/不符退出 2），
    检测 LV6* 抑制/选项覆写（硬规则退出 1），并把 LV6B001 事实归整为分层观测数据结构。
    """
    roslyn_version = ""
    layered_using_directives: list[dict] = []
    layered_references: list[dict] = []
    layered_namespaces: list[dict] = []
    layered_defines: list[dict] = []
    layered_reflections: list[dict] = []
    layered_unresolved: list[dict] = []
    layered_unlayered_files: list[str] = []
    partial_groups: dict[str, dict] = {}
    all_ivt: list[dict] = []
    source_suppressions: list[dict] = []

    expected_fact_root = (repo / FACT_ROOT_REL).resolve().as_posix().rstrip("/") + "/"
    expected_pres_root = (repo / PRESENTATION_ROOT_REL).resolve().as_posix().rstrip("/") + "/"

    for name in PROJECT_NAMES:
        manifest = manifests[name]
        sarif_raw = manifest.get("sarif")
        if not isinstance(sarif_raw, str) or not sarif_raw:
            raise GateError(f"工程 {name} 的回执缺少 sarif 路径。")
        # 回执记的是构建当时的绝对路径（门禁的暂存区）；证据发布后暂存区即消失，
        # 所以一律按文件名在本轮审计目录内定位，并核对文件名与工程、目标框架绑定。
        expected_name = f"{name}.{manifest['project'].get('target_framework')}.sarif"
        recorded_name = Path(sarif_raw).name
        if recorded_name != expected_name:
            raise GateError(f"工程 {name} 的回执 sarif 路径与工程名不符：{recorded_name}（预期 {expected_name}）。")
        sarif_path = audit_dir / recorded_name
        hb, raw_facts, sarif_digest, sarif_run = read_sarif_evidence(sarif_path, name, nonce)
        if not roslyn_version:
            roslyn_version = str(hb.get("sdk") or "")

        # 心跳参数回显校验（不一致说明回执与分析器失配 → 2）。
        watched_roots = heartbeat_json_list(hb, "watched_roots", name)
        if tuple(watched_roots) != WATCHED_ROOTS:
            raise GateError(f"工程 {name} 的心跳 watched_roots 不符：{watched_roots!r}")
        if str(hb.get("fact_root") or "").rstrip("/") + "/" != expected_fact_root:
            raise GateError(f"工程 {name} 的心跳 fact_root 不符：{hb.get('fact_root')!r}（预期 {expected_fact_root}）")
        if str(hb.get("presentation_root") or "").rstrip("/") + "/" != expected_pres_root:
            raise GateError(f"工程 {name} 的心跳 presentation_root 不符：{hb.get('presentation_root')!r}")

        scan_failures = heartbeat_json_list(hb, "scan_failures", name)
        if scan_failures:
            raise GateError(f"工程 {name} 的分析器扫描出现异常（{len(scan_failures)} 棵树）：{scan_failures[0]}")

        trees_count = heartbeat_int(hb, "trees", name)
        files_count = heartbeat_int(hb, "files", name)

        # 心跳里记录的编译期 LV6* 诊断选项覆写与源码抑制 → 硬规则 1。
        option_groups: dict[tuple[str, str, str], list[str]] = {}
        for opt in heartbeat_json_list(hb, "options", name):
            if not isinstance(opt, dict):
                continue
            severity = str(opt.get("severity") or "")
            key = str(opt.get("key") or "")
            scope = str(opt.get("file") or "")
            if scope not in ("", "commandline"):
                scope = _repo_relative_from_fact(repo, scope) or scope
            if severity.lower() not in ("", "info", "default"):
                option_groups.setdefault((key, severity, scope in ("", "commandline")), []).append(scope)

        for (key, severity, is_global), trees in sorted(option_groups.items()):
            if is_global:
                findings.append(
                    Finding(HARD, "分析器防篡改", f"{name}：禁止在命令行或全局配置里把 {key} 级别改为 {severity}", name)
                )
            else:
                findings.append(
                    Finding(
                        HARD,
                        "分析器防篡改",
                        f"{name}：{key} 的编译期级别在 {len(trees)} 棵语法树上被改为 {severity}（首例 {trees[0]}）",
                        trees[0],
                    )
                )

        compile_paths = {manifest_item_path(repo, entry) for entry in manifest["items"]["Compile"]}
        handwritten = {path for path in compile_paths if not Path(path).is_absolute() and not _is_obj_or_bin(path)}
        for sup in heartbeat_json_list(hb, "suppressions", name):
            _require_object(sup, f"工程 {name} 的源码抑制")
            where = _repo_relative_from_fact(repo, _require_string(sup.get("file"), "抑制位置"))
            line = heartbeat_int(sup, "line", name)
            kind = _require_string(sup.get("kind"), "抑制种类")
            codes = _require_string(sup.get("codes"), "抑制编号")
            detail = _require_string(sup.get("detail"), "抑制参数")
            scope = _require_string(sup.get("scope"), "抑制范围 scope")
            if not scope:
                raise GateError(f"工程 {name} 的 {where}:{line} 抑制范围 scope 为空。")
            rule_ids = codes.split(",") if kind == "pragma" else [codes.partition(":")[0]]
            if kind in ("pragma", "suppressmessage", "unconditional_suppressmessage") and any(
                code.strip() in ("", "*") or code.strip().upper().startswith("LV6") for code in rule_ids
            ):
                label = codes or "（全部警告）"
                findings.append(Finding(HARD, "分析器防篡改", f"{where}:{line}：禁止源码级抑制 {kind} {label}", where))
            if where in handwritten:
                source_suppressions.append(dict(project=name, file=where, line=line, kind=kind, codes=codes, detail=detail, scope=scope))

        for entry in heartbeat_json_list(hb, "ivt", name):
            if not isinstance(entry, dict):
                continue
            all_ivt.append(
                {
                    "project": name,
                    "file": _repo_relative_from_fact(repo, str(entry.get("file") or "")),
                    "line": int(entry.get("line") or 0),
                    "target": str(entry.get("target") or ""),
                }
            )

        # 完整性锚点：收集本工程全部 file 事实，与回执 Compile 项、心跳 trees/files 计数及磁盘 sha256 逐一核对。
        file_facts: dict[str, dict] = {}
        for item in raw_facts:
            kind = str(item.get("kind") or "")
            if kind == "file":
                rel = _repo_relative_from_fact(repo, str(item.get("path") or ""))
                if not rel or rel in file_facts:
                    raise GateError(f"工程 {name} 有路径为空或重复的 file 事实：{rel!r}。")
                require_sha256(item.get("sha256"), f"工程 {name} 的 file 事实 {rel}")
                file_facts[rel] = item

        if len(file_facts) != trees_count or files_count != trees_count:
            raise GateError(
                f"工程 {name} 的 SARIF file 事实数（{len(file_facts)}）与心跳 trees/files（{trees_count}/{files_count}）不一致：部分语法树未完成扫描。"
            )

        for rel in sorted(compile_paths):
            if rel not in file_facts:
                raise GateError(f"工程 {name} 的回执 Compile 项 {rel} 在 SARIF 中缺失 file 事实（分析器漏扫或 SARIF 截断）。")
            disk = repo / rel
            if not disk.is_file():
                raise GateError(f"工程 {name} 的回执 Compile 项 {rel} 缺少磁盘源文件。")
            if source_sha256(disk) != file_facts[rel]["sha256"]:
                raise GateError(f"工程 {name} 的源文件 {rel} 磁盘内容与 SARIF 记录的 sha256 不一致（SARIF 已陈旧）。")
            if rel in handwritten and rel.lower().endswith((".designer.cs", ".generated.cs", ".g.cs", ".g.i.cs")):
                source_suppressions.append(dict(project=name, file=rel, line=1, kind="generated_filename", codes="", detail="", scope="file"))

        expected_count = heartbeat_int(hb, "facts", name)
        if len(raw_facts) != expected_count:
            raise GateError(f"工程 {name} 的 SARIF 事实共 {len(raw_facts)} 条，心跳登记 {expected_count} 条。", EXIT_DRIFT)
        if sarif_digest != manifest["sarif_sha256"]:
            raise GateError(f"工程 {name} 的 SARIF 事实摘要与构建回执不一致。", EXIT_DRIFT)

        if on_sarif is not None:
            on_sarif(name, sarif_run, hb, file_facts)
        if name != LAYERED_PROJECT:
            continue

        # 汇总 Lv6.Remark 事实根下全部手写文件的未分层清单与带位置事实。
        for rel in sorted(file_facts):
            if not rel.startswith(FACT_ROOT_REL + "/") or _is_obj_or_bin(rel):
                continue
            layer = _layer_of(rel)
            if layer == "unlayered":
                layered_unlayered_files.append(rel)

        for item in raw_facts:
            kind = str(item.get("kind") or "")
            if kind == "file":
                continue
            rel = _repo_relative_from_fact(repo, str(item.get("path") or ""))
            line = int(item.get("line") or 0)
            layer = _layer_of(rel) or "unlayered"
            if kind == "define":
                layered_defines.append({"file": rel, "layer": layer, "line": line, "text": str(item.get("text") or "")})
            elif kind == "using":
                if str(item.get("unresolved") or "").lower() == "true":
                    layered_unresolved.append(
                        {"file": rel, "layer": layer, "line": line, "target": str(item.get("target") or ""), "text": str(item.get("text") or "")}
                    )
                else:
                    layered_using_directives.append(
                        {
                            "file": rel,
                            "layer": layer,
                            "line": line,
                            "syntax": str(item.get("syntax") or ""),
                            "target": str(item.get("target") or ""),
                            "symbol": str(item.get("symbol") or ""),
                            "text": str(item.get("text") or ""),
                            "global": str(item.get("global") or "").lower() == "true",
                        }
                    )
            elif kind == "reference":
                layered_references.append(
                    {
                        "file": rel,
                        "layer": layer,
                        "line": line,
                        "target": str(item.get("target") or ""),
                        "symbol": str(item.get("symbol") or ""),
                        "symbol_kind": str(item.get("symbol_kind") or ""),
                        "syntax": str(item.get("syntax") or ""),
                    }
                )
            elif kind == "namespace":
                layered_namespaces.append({"file": rel, "layer": layer, "line": line, "namespace": str(item.get("namespace") or "")})
            elif kind == "reflection":
                layered_reflections.append({"file": rel, "layer": layer, "line": line, "text": str(item.get("text") or "")})
            elif kind == "unresolved":
                layered_unresolved.append(
                    {"file": rel, "layer": layer, "line": line, "target": str(item.get("target") or ""), "text": str(item.get("text") or "")}
                )
            elif kind == "partial":
                pid = str(item.get("symbol") or "")
                if not pid:
                    continue
                slot = partial_groups.setdefault(
                    pid,
                    {
                        "id": pid,
                        "namespace": str(item.get("namespace") or ""),
                        "type": str(item.get("type") or ""),
                        "arity": int(item.get("arity") or 0),
                        "parts": set(),
                        "layers": set(),
                    },
                )
                slot["parts"].add(rel)
                slot["layers"].add(layer)

    cross_layer_partials = [
        {
            "id": entry["id"],
            "namespace": entry["namespace"],
            "type": entry["type"],
            "arity": entry["arity"],
            "parts": sorted(entry["parts"]),
            "layers": sorted(entry["layers"]),
        }
        for entry in partial_groups.values()
        if len(entry["layers"]) > 1
    ]
    cross_layer_partials.sort(key=lambda item: item["id"])

    return {
        "layered_project": LAYERED_PROJECT,
        "watched_roots": list(WATCHED_ROOTS),
        "roslyn": roslyn_version,
        "using_directives": layered_using_directives,
        "references": layered_references,
        "namespace_declarations": layered_namespaces,
        "define_directives": layered_defines,
        "reflection_strings": layered_reflections,
        "unresolved": layered_unresolved,
        "declaration_errors": [],
        "internals_visible_to": all_ivt,
        "source_suppressions": sorted(source_suppressions, key=lambda row: (row["project"], row["file"], row["line"],
                                                                          row["kind"], row["codes"], row["detail"], row["scope"])),
        "cross_layer_partials": cross_layer_partials,
        "unlayered_files": sorted(set(layered_unlayered_files)),
    }


def observe_layering(repo: Path, facts: dict, frozen_unlayered: frozenset, findings: list) -> dict:
    """把 Roslyn 事实归类：硬规则直接成发现；例外与跨目录 partial 产出可登记的观测值。"""
    if facts.get("layered_project") != LAYERED_PROJECT or tuple(facts.get("watched_roots") or ()) != WATCHED_ROOTS:
        raise GateError("边界事实的工程或监视根与脚本不一致：静态审计工具与 check_boundaries.py 版本不匹配。")
    reverse: dict = {}
    partials: list[dict] = []

    def register(item: dict, target: str, symbol: str | None) -> None:
        entry = reverse.setdefault(item["file"], {"file": item["file"], "from": LAYER_LABEL[item["layer"]], "targets": {}})
        slot = entry["targets"].setdefault(target, {"target": target, "using": False, "symbols": set()})
        if symbol is None:
            slot["using"] = True
        elif symbol:
            slot["symbols"].add(symbol)

    for directive in facts["using_directives"]:
        layer = str(directive.get("layer") or "")
        target = str(directive.get("target") or "")
        where = f"{directive['file']}:{directive.get('line', 0)}"
        if directive.get("global"):
            # global using 让目标命名空间（或其祖先命名空间）对整个工程可见：与声明文件所在层无关，一律硬规则。
            # 分析器只在目标受看或祖先命名空间暴露受看根（如 global using global::Lv6.Remark;）时才输出该事实。
            if is_watched(target) or any(root.startswith(target + ".") for root in WATCHED_ROOTS) or target == "<global namespace>":
                findings.append(
                    Finding(
                        HARD,
                        "global using",
                        f"{where}：全局 using 指向 {target}（{directive.get('text')}），使上层命名空间对整个 {LAYERED_PROJECT} 工程可见",
                        directive["file"],
                    )
                )
            continue
        if not forbidden_for(layer, target):
            continue
        if layer in EXCEPTION_LAYERS:
            symbol = str(directive.get("symbol") or "")
            if symbol:
                register(directive, target, symbol)
            else:
                register(directive, target, None)
        else:
            findings.append(
                Finding(HARD, "未分层文件反向引用", f"{where}：未分层文件不得 using {target}", directive["file"])
            )
    for reference in facts["references"]:
        layer = reference["layer"]
        target = str(reference.get("target") or "")
        if not forbidden_for(layer, target):
            continue
        symbol = str(reference.get("symbol") or "")
        where = f"{reference['file']}:{reference.get('line', 0)}"
        if layer in EXCEPTION_LAYERS:
            register(reference, target, symbol)
        else:
            findings.append(
                Finding(
                    HARD,
                    "未分层文件反向引用",
                    f"{where}：未分层文件引用 {target}（{reference.get('syntax')} → {symbol or reference.get('symbol_kind')}）",
                    reference["file"],
                )
            )
    for declaration in facts["namespace_declarations"]:
        namespace = str(declaration.get("namespace") or "")
        if forbidden_for(declaration["layer"], namespace):
            findings.append(
                Finding(HARD, "上层命名空间声明", f"{declaration['file']}:{declaration.get('line', 0)}：{declaration['layer']} 层声明了 {namespace}", declaration["file"])
            )
    for directive in facts["define_directives"]:
        findings.append(Finding(HARD, "#define", f"{directive['file']}:{directive.get('line', 0)}：禁止在单个源文件里 #define（{directive.get('text')}）", directive["file"]))
    for item in facts["reflection_strings"]:
        findings.append(
            Finding(HARD, "反射字符串", f"{item['file']}:{item.get('line', 0)}：字符串精确等于上层类型全名 {item.get('text')}", item["file"])
        )
    for item in facts["unresolved"]:
        if forbidden_for(item.get("layer", "unlayered"), str(item.get("target") or "")):
            findings.append(Finding(HARD, "未解析引用", f"{item['file']}:{item.get('line', 0)}：{item.get('syntax') or item.get('text')} 指向无法解析的 {item.get('target')}", item["file"]))
        else:
            raise GateError(f"静态审计编译存在未解析的引用（{item['file']}:{item.get('line', 0)} {item.get('syntax') or item.get('text')}），与真实构建不一致。")
    for item in facts["declaration_errors"]:
        raise GateError(f"静态审计无法归类类型声明：{item}")
    for item in facts["internals_visible_to"]:
        if item["target"] not in PROJECT_RULES.get(item["project"], {}).get("friends", set()):
            allowed = ", ".join(sorted(PROJECT_RULES.get(item["project"], {}).get("friends", set()))) or "无"
            findings.append(
                Finding(HARD, "InternalsVisibleTo", f"{item['file']}:{item.get('line', 0)}：{item['project']} → {item['target']} 不在允许的 Friend 程序集内（允许：{allowed}）", item["file"])
            )
    for partial in facts["cross_layer_partials"]:
        partials.append(
            {
                "id": partial["id"],
                "namespace": partial["namespace"],
                "type": partial["type"],
                "arity": int(partial.get("arity") or 0),
                # 部件只登记文件路径：声明行号随代码移动，不属于边界身份。
                "parts": sorted(part.rsplit(":", 1)[0] if part.rsplit(":", 1)[-1].isdigit() else part for part in partial["parts"]),
                "layers": sorted(set(partial["layers"])),
            }
        )
    partials.sort(key=lambda item: item["id"])
    unlayered = sorted(facts["unlayered_files"])
    for relative in unlayered:
        if relative not in frozen_unlayered:
            findings.append(
                Finding(
                    HARD,
                    "未分层文件",
                    f"新增未分层源文件 {relative}：先迁入 Core／Hosting／Presentation 分层目录（未分层文件只收不扩，--write-baseline --force 也不例外）",
                    relative,
                )
            )
    # XAML 只能出现在 Presentation 分层目录。
    project_dir = (repo / PROJECTS[LAYERED_PROJECT]).parent
    for path in sorted(project_dir.rglob("*.axaml")):
        relative = rel_path(repo, path)
        if _first_segment(relative, "src") and {"bin", "obj"} & set(relative.split("/")):
            continue
        if len(relative.split("/")) < 3 or _first_segment(relative, "src/Lv6.Remark") != LAYER_DIR["presentation"]:
            findings.append(Finding(HARD, "XAML", f"{relative}：XAML 只能位于 src/{LAYERED_PROJECT}/{LAYER_DIR['presentation']}/ 下", relative))
    reverse_list = [
        {
            "file": entry["file"],
            "from": entry["from"],
            "to": sorted(entry["targets"]),
            "targets": [
                {"target": target, "using": slot["using"], "symbols": sorted(slot["symbols"])} for target, slot in sorted(entry["targets"].items())
            ],
        }
        for entry in sorted(reverse.values(), key=lambda item: item["file"])
    ]
    return {"reverse_dependencies": reverse_list, "cross_layer_partials": partials, "unlayered_files": unlayered}


# ---------------------------------------------------------------- 比对


def compare(baseline: dict, observed: dict, findings: list) -> int:
    """把观测值与基线逐条比对，差异写入 findings。返回本节新增的差异条数。"""
    before = len(findings)
    base_projects = baseline["projects"]
    for path in sorted(set(base_projects) | set(observed["projects"])):
        if path not in observed["projects"] or path not in base_projects:
            missing = path not in observed["projects"]
            findings.append(Finding(STALE if missing else HARD, "工程", f"{path}：基线登记的工程已不在解决方案里" if missing else f"{path}：新工程未登记", path))
            continue
        base, seen = base_projects[path], observed["projects"][path]
        if base["name"] != seen["name"]:
            findings.append(Finding(CHANGED, "工程", f"{path}：工程名由 {base['name']} 变为 {seen['name']}", path))
        for key in ("project_references", "framework_references"):
            _compare_values(path, key, base[key], seen[key], findings, hard_when_new=(key == "project_references"))
        _compare_package_refs(path, base["package_references"], seen["package_references"], findings)
        _compare_dict_lists(path, "references", base["references"], seen["references"], ("include", "hint_path"), findings)
        _compare_dict_lists(path, "assembly_references", base["assembly_references"], seen["assembly_references"], ("path",), findings)
        _compare_dict_lists(path, "linked_sources", base["linked_sources"], seen["linked_sources"], ("path",), findings)
    base_tools, seen_tools = baseline["tool_projects"], observed["tool_projects"]
    for path in sorted(set(base_tools) | set(seen_tools)):
        if path not in seen_tools or path not in base_tools:
            missing = path not in seen_tools
            findings.append(Finding(STALE if missing else HARD, "工具工程", f"{path}：工具工程登记已失效" if missing else f"{path}：工具工程未登记", path))
            continue
        base, seen = base_tools[path], seen_tools[path]
        for key in ("project_references", "framework_references"):
            _compare_values(path, key, base[key], seen[key], findings, hard_when_new=(key == "project_references"))
        _compare_package_refs(path, base["package_references"], seen["package_references"], findings)
    _compare_reverse(baseline["reverse_dependencies"], observed["reverse_dependencies"], findings)
    _compare_partials(baseline["cross_layer_partials"], observed["cross_layer_partials"], findings)
    # R6′①：未分层文件只能收缩不得回添。已不在基线里的冻结文件即使放回磁盘也按硬规则拦截（--force 同样拦截）。
    for relative in sorted(set(baseline["unlayered_files"]) - set(observed["unlayered_files"])):
        findings.append(Finding(STALE, "未分层文件", f"基线登记的未分层文件已删除或已迁入分层目录：{relative}", relative))
    for relative in sorted(set(observed["unlayered_files"]) - set(baseline["unlayered_files"])):
        findings.append(
            Finding(
                HARD,
                "未分层文件",
                f"未分层文件 {relative} 已不在基线中（未分层文件只收不扩，迁出后不得重新加入，--force 也不例外）",
                relative,
            )
        )
    return len(findings) - before


def _compare_values(path: str, key: str, base: list, seen: list, findings: list, hard_when_new: bool) -> None:
    for value in sorted(set(base) - set(seen)):
        findings.append(Finding(STALE, key, f"{path}：基线登记的 {value} 已不存在", path))
    for value in sorted(set(seen) - set(base)):
        findings.append(Finding(HARD if hard_when_new else NEW, key, f"{path} → {value}：不在基线中", path))


def _compare_package_refs(path: str, base: list, seen: list, findings: list) -> None:
    base_map = {item["include"]: item for item in base}
    seen_map = {item["include"]: item for item in seen}
    for include in sorted(set(base_map) - set(seen_map)):
        findings.append(Finding(STALE, "package_references", f"{path}：基线登记的包 {include} 已不再引用", path))
    for include in sorted(set(seen_map) - set(base_map)):
        findings.append(Finding(NEW, "package_references", f"{path} → {include}：不在基线中", path))
    for include in sorted(set(base_map) & set(seen_map)):
        if base_map[include].get("version") and seen_map[include].get("version") and base_map[include]["version"] != seen_map[include]["version"]:
            say(f"  提示：{path} 的包 {include} 版本由 {base_map[include]['version']} 变为 {seen_map[include]['version']}（版本不属于边界约束，不判失败）")
        for key in ("private_assets", "aliases"):
            if str(base_map[include].get(key) or "") != str(seen_map[include].get(key) or ""):
                findings.append(
                    Finding(CHANGED, "package_references", f"{path} → {include}：{key} 由 {base_map[include].get(key) or ''!r} 变为 {seen_map[include].get(key) or ''!r}", path)
                )


def _compare_dict_lists(path: str, key: str, base: list, seen: list, fields: tuple, findings: list) -> None:
    base_keys = {tuple(str(item.get(field) or "") for field in fields) for item in base}
    seen_keys = {tuple(str(item.get(field) or "") for field in fields) for item in seen}
    for values in sorted(base_keys - seen_keys):
        findings.append(Finding(STALE, key, f"{path}：基线登记的 {key} 已不存在：{values[0]}", path))
    for values in sorted(seen_keys - base_keys):
        findings.append(Finding(NEW, key, f"{path}：新增 {key}：{values[0]}", path))


def reverse_triples(entries: list) -> set[tuple[str, str, str]]:
    triples = set()
    for entry in entries:
        for target in entry["targets"]:
            if target.get("using"):
                triples.add((entry["file"], target["target"], USING_SYMBOL))
            for symbol in target.get("symbols", []):
                triples.add((entry["file"], target["target"], symbol))
    return triples


def _compare_reverse(base: list, seen: list, findings: list) -> None:
    base_files = {entry["file"] for entry in base}
    seen_files = {entry["file"] for entry in seen}
    base_triples, seen_triples = reverse_triples(base), reverse_triples(seen)
    for file, target, symbol in sorted(seen_triples - base_triples):
        if file not in base_files:
            message = f"{file} → {target}：新增反向引用（{symbol}），ARCHITECTURE.md §5 未登记此例外"
        else:
            message = (
                f"{file} → {target}：例外文件里新增上层符号 {symbol}，不在 ARCHITECTURE.md §5 该行的允许符号里"
                "（先登记进 §5，--write-baseline 才接受；未经登记时 --write-baseline 同样拒绝）"
            )
        findings.append(Finding(NEW, "reverse_dependencies", message, file, (file, target, symbol)))
    for file, target, symbol in sorted(base_triples - seen_triples):
        if file not in seen_files:
            findings.append(Finding(STALE, "reverse_dependencies", f"{file}：基线登记的反向依赖例外已消失", file))
        else:
            findings.append(Finding(STALE, "reverse_dependencies", f"{file} → {target}：已登记的引用 {symbol} 已删除，需收缩基线", file))


def _compare_partials(base: list, seen: list, findings: list) -> None:
    base_map = {entry["id"]: entry for entry in base}
    seen_map = {entry["id"]: entry for entry in seen}
    for key in sorted(set(base_map) - set(seen_map)):
        findings.append(Finding(STALE, "cross_layer_partials", f"{base_map[key]['id']}：基线登记的跨目录 partial 已不再跨层", base_map[key]["id"]))
    for key in sorted(set(seen_map) - set(base_map)):
        entry = seen_map[key]
        findings.append(
            Finding(
                NEW,
                "cross_layer_partials",
                f"{entry['id']}：新增跨目录 partial（{' + '.join(entry['layers'])}；{', '.join(entry['parts'])}）",
                entry["id"],
                # R6′②：按含命名空间与泛型元数的完整 docid（例如 T:Lv6.Remark.Core.Annotations.ArrowAnnotation）准入，不按裸类型名。
                (entry["id"],),
            )
        )
    for key in sorted(set(base_map) & set(seen_map)):
        base_parts, seen_parts = base_map[key]["parts"], seen_map[key]["parts"]
        if base_parts != seen_parts:
            added = [part for part in seen_parts if part not in base_parts]
            findings.append(
                Finding(
                    CHANGED,
                    "cross_layer_partials",
                    f"{seen_map[key]['id']}：partial 部件位置已变化（{', '.join(seen_parts)}）",
                    seen_map[key]["id"],
                    tuple(added),
                )
            )


# ---------------------------------------------------------------- 入口


def parse_args(argv: list[str]):
    if argv and argv[0] == "build":
        parser = argparse.ArgumentParser(prog="check_boundaries.py build", description="带 Audit.targets 钩子执行 Release x64 构建（供 build/check.sh 第 2 步调用）")
        parser.add_argument("--repo", default=".", help="仓库根目录（默认当前目录）")
        parser.add_argument("--results-dir", required=True, help="本轮门禁结果目录（写 build.txt 与 audit/ 子目录）")
        parser.add_argument("--dotnet", help="dotnet 可执行文件（默认取 PATH）")
        parsed = parser.parse_args(argv[1:])
        parsed.command = "build"
        return parsed

    parser = argparse.ArgumentParser(description="架构边界门禁（D129）")
    parser.add_argument("--repo", default=".", help="仓库根目录（默认当前目录）")
    parser.add_argument("--baseline", help="基线文件（默认 <仓库根>/build/boundary-baseline.json）")
    parser.add_argument("--audit-dir", help="直接消费已有的审计目录（不重新构建；build/check.sh 使用）")
    parser.add_argument(
        "--write-baseline", action="store_true", help="把当前观测值写入基线：只收缩或刷新；硬规则与未逐符号写进 ARCHITECTURE.md §5 的新增例外一律拒绝"
    )
    parser.add_argument("--force", action="store_true", help="配合 --write-baseline 恢复或迁移基线，抑制变更还须给出 --note")
    parser.add_argument("--note", help="批准抑制变更的决策号与原因，例如 D129: 说明")
    parser.add_argument("--keep-audit", action="store_true", help="打印并保留本轮审计目录")
    parser.add_argument("--dotnet", help="dotnet 可执行文件（默认取 PATH）")
    parsed = parser.parse_args(argv)
    if parsed.note is not None and not parsed.write_baseline:
        parser.error("--note 需与 --write-baseline 同用")
    parsed.command = "check"
    return parsed


def run_build_step(repo: Path, results_dir: Path, dotnet_override: str | None) -> int:
    """build/check.sh 第 2 步与独立运行的唯一共享构建入口。
    ① 先构建静态审计工具（同令牌、产出工具回执并复制到本轮暂存路径）；
    ② 再以 --no-incremental + Audit.targets 构建解决方案，日志落到 <results_dir>/build.txt，回执与 SARIF 落到 <results_dir>/audit/；
    ③ 校验构建摘要严格为 0 Warning(s) 与 0 Error(s)。
    """
    reject_response_files(repo)
    dotnet = dotnet_override or find_dotnet()
    restore_if_needed(repo, dotnet)
    audit_dir = results_dir / "audit"
    audit_dir.mkdir(parents=True, exist_ok=True)
    nonce = new_token()
    context = BuildContext()
    staged_dll, _ = build_static_audit_tool(repo, dotnet, audit_dir, nonce, log=results_dir / "audit-tool-build.txt",
                                           echo=False, context=context)
    build_log = results_dir / "build.txt"
    code, output, _ = run_audited_solution_build(
        repo,
        dotnet,
        audit_dir,
        nonce,
        staged_dll,
        log=build_log,
        context=context,
        echo=True,
    )
    # 清理暂存分析器副本：证据目录只保留可读文本（回执、SARIF、日志），不发布二进制 dll。
    shutil.rmtree(audit_dir / ".analyzer", ignore_errors=True)
    if code != 0:
        raise_build_failure(output, code, "审计构建", nonce)
    if not re.search(r"^\s*0 Warning\(s\)", output, re.MULTILINE) or not re.search(r"^\s*0 Error\(s\)", output, re.MULTILINE):
        raise GateError("构建摘要不是 0 警告 0 错误。", exit_code=EXIT_DRIFT)
    return EXIT_OK


def build_observed(repo: Path, projects: dict, tool: dict, layering: dict, sdk_version: str, roslyn: str, baseline: dict | None) -> dict:
    """组装可写入基线的观测值；既有例外的编号与原因按文件沿用。"""
    known = {entry["file"]: entry for entry in baseline["reverse_dependencies"]} if baseline else {}
    next_number = max((int(str(entry["id"]).lstrip("R")) for entry in known.values() if str(entry["id"]).lstrip("R").isdigit()), default=0) + 1
    reverse = []
    for entry in layering["reverse_dependencies"]:
        entry = dict(entry)
        old = known.get(entry["file"])
        if old:
            entry["id"], entry["reason"] = int(str(old["id"]).lstrip("R")), str(old["reason"])
        else:
            entry["id"] = next_number
            entry["reason"] = "（待在 ARCHITECTURE.md §5 补充现状说明）"
            next_number += 1
        reverse.append(entry)
    reverse.sort(key=lambda entry: entry["id"])
    return {
        "schema": BASELINE_SCHEMA,
        "version": BASELINE_VERSION,
        "source": {
            "commit": git_head(repo),
            "recorded_on": utc_now(),
            "architecture": "ARCHITECTURE.md §1 与 §5",
            "evaluation": (
                "dotnet build lv6-remark.sln -c Release -p:Platform=x64 --no-incremental -p:ProvideCommandLineArgs=true "
                f"-p:CustomAfterDirectoryBuildTargets={AUDIT_TARGETS}（真实编译期 Lv6AuditAnalyzer SARIF v2.1 ＋ 构建回执）"
            ),
            "sdk_version": sdk_version,
            "roslyn_version": roslyn,
        },
        "projects": dict(sorted(projects.items())),
        "tool_projects": dict(sorted(tool.items())),
        "reverse_dependencies": reverse,
        "cross_layer_partials": layering["cross_layer_partials"],
        "unlayered_files": layering["unlayered_files"],
    }


def write_boundary_baseline(path: Path, observed: dict):
    """审核与序列化完成后才原子替换，写盘失败仍保留旧登记。"""
    validate_baseline(observed)
    path.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.NamedTemporaryFile(dir=path.parent, prefix=".boundary-", delete=False) as temp:
        staged = Path(temp.name)
    try:
        write_json(staged, observed)
        if path.exists():
            shutil.copymode(path, staged)
        os.replace(staged, path)
    finally:
        staged.unlink(missing_ok=True)


def architecture_allowed(repo: Path, findings: list) -> bool:
    """写模式的准入：硬规则一律拒绝；新增反向依赖逐三元组核对 ARCHITECTURE.md §5，新增跨目录 partial 须按完整 docid 在 §5 登记。
    抑制写入的决策审核先转为发现，统一参与硬规则判断。"""
    table, partial_names, format_error = parse_section5(architecture_section5(repo))
    allowed = True
    for finding in findings:
        if finding.level == HARD:
            allowed = False
        elif finding.level == NEW and finding.category == "reverse_dependencies":
            file, target, symbol = finding.details or (finding.subject, "", "")
            if table is None:
                reason = f"ARCHITECTURE.md {format_error}"
            elif not any(key[0] == file for key in table):
                reason = "§5 无此文件行"
            elif (file, target) not in table:
                reason = "该行未列此方向"
            elif symbol not in table[(file, target)]:
                reason = "该行未列此符号"
            else:
                continue
            allowed = False
            finding.message += f"；--write-baseline 拒绝：缺失 §5 登记：文件={file} 方向={target} 符号={symbol}（{reason}）"
        elif finding.category == "cross_layer_partials" and finding.level in (NEW, CHANGED) and finding.details:
            missing = [name for name in finding.details if name not in partial_names]
            if missing or table is None:
                allowed = False
                shown = "、".join(missing) if missing else finding.subject
                suffix = f"ARCHITECTURE.md {format_error}" if table is None else "§5 跨目录 partial 段落未登记完整 docid"
                finding.message += f"；--write-baseline 拒绝：缺失 §5 登记：{suffix}：{shown}"
    return allowed


def next_command(options, *args, offline=False):
    command = ["python3", "tools/check_boundaries.py"]
    if options.repo != ".":
        command.extend(["--repo", options.repo])
    if getattr(options, "baseline", None):
        command.extend(["--baseline", options.baseline])
    if offline and options.audit_dir:
        command.extend(["--audit-dir", options.audit_dir])
    return shlex.join([*command, *args])


@dataclass(frozen=True)
class Admission:
    code: int
    hint: str = ""


def admission(repo, findings, options, recovery, migration):
    hard = not architecture_allowed(repo, findings)
    guarded = migration or any(f.category == _GUARDED_CONFIG or
                               (f.category == _SOURCE_SUPPRESSION and f.level == NEW) for f in findings)
    restoring = recovery and not (options.write_baseline and options.force)
    code = EXIT_INFRA if restoring else EXIT_DRIFT
    if hard:
        return Admission(code, "修复硬规则或补齐上列 §5 登记后执行 " + next_command(options))
    args = ["--write-baseline"]
    if guarded or recovery:
        args.append("--force")
    if guarded:
        args.extend(["--note", "D129: 迁移原因" if migration else "Dxxx: 原因"])
    approved = (options.note is not None and registered_decision(repo, options.note)
                and (not migration or options.note.strip().startswith("D129:")))
    if options.write_baseline and not restoring:
        if options.note is not None and not approved:
            findings.append(Finding(HARD, "抑制准入", "--note 须含 DECISIONS.md 已登记的决策号与原因。"))
        elif not guarded or options.force and approved:
            return Admission(EXIT_OK)
    elif not recovery and not findings:
        return Admission(EXIT_OK)
    prefix = "优先恢复已提交基线。确认需要恢复或迁移时，" if recovery else ""
    prefix += "经 DECISIONS.md 决策批准并填写实际原因后执行 " if guarded else "核对差异后执行 "
    return Admission(code, prefix + next_command(options, *args, offline=True))


def print_findings(findings: list, title: str) -> None:
    say(f"  {title}（{len(findings)} 条）：")
    for finding in findings:
        say(f"    [{finding.level}·{finding.category}] {finding.message}")


def print_summary(observed: dict) -> None:
    projects = observed["projects"]
    packages = sum(len(entry["package_references"]) for entry in projects.values())
    references = sum(len(entry["project_references"]) for entry in projects.values())
    say(f"  构建期引用图：5 个工程，直接项目引用 {references} 条、包引用 {packages} 条，框架引用仅 {ALLOWED_FRAMEWORK}；工具工程 {len(observed['tool_projects'])} 个")
    say(
        f"  分层：反向依赖例外 {len(observed['reverse_dependencies'])} 条、跨目录 partial {len(observed['cross_layer_partials'])} 个、"
        f"未分层文件 {len(observed['unlayered_files'])} 个"
    )


def main(argv=None) -> int:
    raw_argv = sys.argv[1:] if argv is None else list(argv)
    options = parse_args(raw_argv)
    repo = Path(options.repo).resolve()
    if options.command == "build":
        try:
            return run_build_step(repo, Path(options.results_dir).resolve(), options.dotnet)
        except GateError as error:
            say(f"错误：{error}")
            if error.exit_code == EXIT_INFRA:
                say("修复证据或重新采集 " + next_command(options, "--keep-audit"))
            else:
                say("修复后执行 " + next_command(options))
            return error.exit_code
        except KeyboardInterrupt:
            return 130
        except Exception as error:  # noqa: BLE001 —— 门禁失败关闭
            say(f"错误：{type(error).__name__}: {error}")
            return EXIT_INFRA

    # 独立触发构建时包进工作区锁（--audit-dir 复核模式只读，不拿写锁；在 check.sh 里已持锁会直接穿过）。
    if not options.audit_dir:
        ensure_workspace_lock(repo, raw_argv, Path(__file__).resolve())

    baseline_path = Path(options.baseline).resolve() if options.baseline else repo / DEFAULT_BASELINE
    say(f"== 架构边界检查（仓库：{repo}）")
    try:
        return run(repo, baseline_path, options)
    except GateError as error:
        say(f"错误：{error}")
        if error.exit_code == EXIT_INFRA:
            say("修复证据或重新采集 " + next_command(options, "--keep-audit"))
        else:
            say("修复后执行 " + next_command(options))
        return error.exit_code
    except KeyboardInterrupt:
        return 130
    except Exception as error:  # noqa: BLE001 —— 门禁失败关闭
        say(f"错误：{type(error).__name__}: {error}")
        say("静态检查脚本内部错误，按基础设施问题处理（退出码 2）；请连同完整输出一并报告。")
        return EXIT_INFRA


def run(repo: Path, baseline_path: Path, options) -> int:
    reject_response_files(repo)
    baseline, recovery = load_baseline(repo, baseline_path)
    if recovery:
        say(recovery)
    findings: list[Finding] = []
    # R6′①：允许的未分层文件只收不扩；基线若多出冻结集合之外的条目直接判硬规则，否则收紧为基线交集。
    if baseline is not None:
        for relative in sorted(set(baseline["unlayered_files"]) - FROZEN_UNLAYERED_FILES):
            findings.append(Finding(HARD, "未分层文件", f"{relative}：基线登记了冻结集合之外的未分层文件（未分层文件只收不扩）", relative))
        allowed_unlayered = FROZEN_UNLAYERED_FILES & set(baseline["unlayered_files"])
    else:
        allowed_unlayered = FROZEN_UNLAYERED_FILES

    managed_audit_dir: Path | None = None
    try:
        if options.audit_dir:
            audit_dir = Path(options.audit_dir).resolve()
            meta, build_code, build_output = load_build_meta(audit_dir)
            if meta.get("mode") == "Recommended":
                raise GateError("边界门禁需要首轮严格审计归档。")
            nonce = str(meta["nonce"])
            if build_code != 0:
                raise_build_failure(build_output, build_code, "审计构建", nonce)
        else:
            dotnet = options.dotnet or find_dotnet()
            restore_if_needed(repo, dotnet)
            managed_audit_dir = new_audit_dir(repo)
            audit_dir = managed_audit_dir
            nonce = new_token()
            say("  构建静态审计工具并执行带 Audit.targets 的 Release x64 构建（--no-incremental）")
            context = BuildContext()
            staged_dll, _ = build_static_audit_tool(repo, dotnet, audit_dir, nonce, echo=False, context=context)
            build_code, build_output, meta = run_audited_solution_build(
                repo, dotnet, audit_dir, nonce, staged_dll, context=context, echo=True
            )
            shutil.rmtree(audit_dir / ".analyzer", ignore_errors=True)
            if build_code != 0:
                raise_build_failure(build_output, build_code, "审计构建", nonce)

        context = BuildContext.from_meta(meta)
        if context.mode != "strict":
            raise GateError("边界门禁仅接受严格语境的审计证据。")
        manifests, tool_receipt, extra_projects = load_receipts(audit_dir, nonce, meta)
        for name in check_build_log_markers(build_output, nonce):
            findings.append(Finding(HARD, "工程登记", f"构建日志里出现未登记工程 {name} 的审计标记：它被加进了 lv6-remark.sln（或引用了审计目标）", name))
        for name in extra_projects:
            findings.append(Finding(HARD, "工程登记", f"审计目录里出现未登记工程的构建回执：{name}", name))

        check_repository_shape(repo, findings)
        configuration = observe_compiler_inputs(repo, audit_dir, manifests, tool_receipt, findings, context=context)
        projects = observe_projects(repo, manifests, allowed_unlayered, findings, assets_by_name=configuration.assets)
        tool = observe_tool(repo, tool_receipt, findings, context=context, assets=configuration.assets[TOOL_NAME])
        facts = load_sarif_facts(repo, audit_dir, manifests, nonce, findings)
        layering = observe_layering(repo, facts, allowed_unlayered, findings)

        sdk_version = str(manifests[LAYERED_PROJECT]["project"].get("sdk_version") or "")
        observed = build_observed(
            repo, projects, tool, layering, sdk_version, str(facts.get("roslyn") or ""), baseline
        )
        observed["analyzer_configs"] = configuration.configs
        observed["diagnostic_policy"] = configuration.diagnostic_policy
        observed["source_suppressions"] = facts["source_suppressions"]
        prior = baseline or {}
        compare_suppressions(prior, observed, configuration, findings)
        check_migration(prior, observed, findings)
        if baseline is not None:
            recorded = baseline["source"].get("sdk_version") if isinstance(baseline.get("source"), dict) else None
            if recorded and recorded != observed["source"]["sdk_version"]:
                say(f"  提示：基线录制用 SDK {recorded}，本机为 {observed['source']['sdk_version']}（元信息不一致，不判失败）")
            compare(baseline, observed, findings)
        else:
            # 从零重建：没有基线可比，按空基线比对，让每一条例外都走 ARCHITECTURE.md §5 的逐符号准入。
            _compare_reverse([], observed["reverse_dependencies"], findings)
            _compare_partials([], observed["cross_layer_partials"], findings)
        decision = admission(repo, findings, options, recovery, prior.get("migrated_from"))
        if decision.code:
            print_findings(findings, "发现")
            say("结果：拒绝写入基线。" if options.write_baseline else "结果：未通过。")
            say(decision.hint)
            return decision.code
        if options.write_baseline:
            note = options.note or prior.get("source", {}).get("suppression_note")
            if note:
                observed["source"]["suppression_note"] = note
            print_findings(findings, "写基线前的差异")
            write_boundary_baseline(baseline_path, observed)
            say(f"结果：基线已写入 {baseline_path}（例外 {len(observed['reverse_dependencies'])} 条、跨目录 partial {len(observed['cross_layer_partials'])} 个、未分层文件 {len(observed['unlayered_files'])} 个）。")
            say("请逐条核对上面的差异，并在提交说明中写明原因。")
            return EXIT_OK
        print_summary(observed)
        say("结果：通过")
        return EXIT_OK
    finally:
        if managed_audit_dir is not None:
            if options.keep_audit:
                say(f"  审计目录保留：{managed_audit_dir}")
            else:
                shutil.rmtree(managed_audit_dir, ignore_errors=True)


if __name__ == "__main__":
    sys.exit(main())
