#!/usr/bin/env python3
"""空白与文件格式门禁（D140）：只校验、不改写工作区，默认不通过（fail-closed）。

做法：先把工作区内容（git 已跟踪的文件，加上没有被 .gitignore 排除的未跟踪文件；拒绝符号链接与子模块）
复制到临时目录（TMPDIR 下的 lv6-format-*），按与原树相同的 SDK 语境在副本内还原后，运行两轮
dotnet format whitespace --verify-no-changes --no-restore --include-generated：
  第一轮（真实校验）：核对全部非豁免编译源码是否符合仓库 .editorconfig 与默认空白规则，通过 --report JSON
  与标准输出采集违规；同时对显式登记豁免的生成文件（仅 src/Lv6.Remark/Localization/Strings.Designer.cs）
  直接核对 .editorconfig 的编码、换行符与文件末换行规则。
  第二轮（逐文件覆写探测）：在副本里删去每个尚未报告违规的非豁免编译文件的末尾换行并重跑格式化器，
  通过 --report JSON 逐文件证明每一个必须校验的源码确实被格式化器读取并应用了规则，而不是被文件名、
  注释头或子目录 .editorconfig 静默跳过。
复制完成后与给出结论前各核对一次工作区文件集合与字节摘要（SHA-256），防止复制或校验期间出现并发编辑拼装态。

受检集合来源：
  1. 统一门禁入口（build/check.sh 传入 --audit-dir）：以本轮 Release x64 审计构建回执（.receipt.json）里的
     仓内 Compile 项为准，并与副本中按 Release x64 还原后的 MSBuild 求值逐工程逐文件交叉核对；缺任何一项退 2。
  2. 独立入口（未传 --audit-dir）：在副本内先还原，再以 Release x64 的 MSBuild 求值取得全部工程的仓内 Compile 项。

中断（SIGINT / SIGTERM）与超时时先强杀格式化器进程组并等待退出，再显式清理临时目录；清理失败如实报告，
不静默吞错。不在工作区写入任何中间产物，也不写出 tools/__pycache__/*.pyc。

用法：python3 tools/check_format.py [--repo 仓库目录] [--solution lv6-remark.sln] [--dotnet 路径]
                                    [--audit-dir 审计目录] [--evidence 文件]
  --dotnet    未传时取 PATH 中的 dotnet；传相对路径时先按 --repo 解析，不存在时交由以副本目录为 cwd 的子进程解析。
  --evidence  完整输出写入该文件（默认 artifacts/format/dotnet-format.txt）；build/check.sh 传入暂存区路径。
退出码：0 全部受检文件通过且逐文件证明已校验；1 有文件不符合规则；2 校验没能完成或无法确认覆盖范围。
修复方法：Configuration=Release Platform=x64 dotnet format whitespace lv6-remark.sln
"""
from __future__ import annotations

import sys

# 入口自身与导入 static_gate_common 均不写出 tools/__pycache__/*.pyc，保持仓库只读语义。
sys.dont_write_bytecode = True

import argparse
import codecs
import json
import os
import re
import shutil
import signal
import subprocess
import tempfile
from pathlib import Path

import static_gate_common as gate

CONFIGURATION = "Release"
PLATFORM = "x64"
PASSED = "结果：通过"
FAILED = "结果：未通过。"

# 显式登记的生成代码豁免清单：仅免除 Roslyn C# 语法空白重排，仍强制校验 .editorconfig 的编码、换行符与末换行。
EXEMPT_GENERATED_FILES = frozenset({"src/Lv6.Remark/Localization/Strings.Designer.cs"})

SOLUTION_ROW = re.compile(r'^Project\([^)]*\) = "[^"]+", "([^"]+\.csproj)", "[^"]*"[ \t]*\r?$', re.M)
WORKSPACE = re.compile(r"^Formatting code files in workspace '(.+)'\.$", re.M)
CONFIG_SOURCE = re.compile(r"^Project (.+?) is using configuration from '(.+)'\.$", re.M)
FORMATTED = re.compile(r"^Formatted (\d+) of (\d+) files\.$", re.M)
COMPLETE = re.compile(r"^Format complete in \d+ms\.$", re.M)
LOAD_WARNING = "Warnings were encountered while loading the workspace"
# 逐条诊断只认整行「绝对路径(行,列): error 码: 说明 [工程]」，允许路径和工程路径包含方括号。
VIOLATION = re.compile(
    r"^(?P<file>(?:/|[A-Za-z]:[\\/])[^\r\n]*?)\((?P<line>\d+),(?P<column>\d+)\): "
    r"error (?P<id>[A-Z][A-Z0-9]*): (?P<message>.+?) \[(?P<project>[^\r\n]+)\]$",
    re.M,
)
CJK = re.compile(r"[\u3400-\u9fff]")
INTERMEDIATE = re.compile(r"(^|/)obj/")
RELEASE_INTERMEDIATE = re.compile(r"(^|/)obj/" + PLATFORM + "/" + CONFIGURATION + "/")


def formatter_environment() -> dict:
    """判定只认英文输出，配置固定为 Release x64：不继承调用方的区域设置与配置。"""
    env = dict(os.environ)
    env.update(
        {
            "LC_ALL": "C.UTF-8",
            "LANG": "C.UTF-8",
            "DOTNET_CLI_UI_LANGUAGE": "en",
            "Configuration": CONFIGURATION,
            "Platform": PLATFORM,
        }
    )
    env.setdefault("DOTNET_NOLOGO", "1")
    env.setdefault("DOTNET_CLI_TELEMETRY_OPTOUT", "1")
    return env


def run(dotnet: str, args: list[str], cwd: Path, env: dict) -> tuple[int, str]:
    return gate._run_command([dotnet, *args], cwd, echo=False, log=None, timeout=gate.subprocess_timeout(), env=env)


def _run_git_bytes(repo: Path, args: list[str]) -> bytes:
    """执行 git 子命令并返回原始字节输出；超时或中断时终止进程组。"""
    limit = gate.subprocess_timeout()
    try:
        with subprocess.Popen(
            ["git", *args],
            cwd=str(repo),
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            start_new_session=True,
        ) as process:
            try:
                stdout, stderr = process.communicate(timeout=limit)
            except subprocess.TimeoutExpired:
                gate._kill_process_group(process)
                raise gate.GateError(f"git {' '.join(args[:2])} 超过 {limit} 秒没有结束，已终止。") from None
            except BaseException:
                gate._kill_process_group(process)
                raise
    except OSError as error:
        raise gate.GateError(f"无法运行 git 列出仓库文件：{error}") from None
    if process.returncode != 0:
        detail = stderr.decode("utf-8", "replace").strip()[-300:]
        raise gate.GateError(f"无法列出仓库文件（git {' '.join(args[:2])} 退出码 {process.returncode}）：{detail}")
    return stdout


def _ensure_no_internal_symlink(repo: Path, rel: str) -> None:
    """检查仓库内路径及中间目录是否含符号链接（含断链）；允许仓库根本身通过符号链接进入。"""
    parts = Path(rel).parts
    if not parts or ".." in parts or Path(rel).is_absolute():
        raise gate.GateError(f"不支持的仓库相对路径：{rel}")
    current = repo
    for part in parts:
        current = current / part
        if current.is_symlink():
            raise gate.GateError(f"不支持仓库内的符号链接（含断链）：{rel}")


def list_workspace_files(repo: Path) -> list[str]:
    """列出工作区已跟踪及未忽略文件，显式拒绝符号链接与 Git 子模块条目。"""
    stage_raw = _run_git_bytes(repo, ["ls-files", "-z", "-s"])
    for entry in stage_raw.decode("utf-8", "surrogateescape").split("\0"):
        if not entry:
            continue
        meta, _, path = entry.partition("\t")
        mode = meta.split(" ", 1)[0]
        if mode == "120000":
            raise gate.GateError(f"不支持仓库内的符号链接：{path}")
        if mode == "160000":
            raise gate.GateError(f"不支持仓库内的子模块条目：{path}")

    listing = _run_git_bytes(repo, ["ls-files", "-z", "-co", "--exclude-standard"])
    repo_resolved = repo.resolve()
    names = sorted({name for name in listing.decode("utf-8", "surrogateescape").split("\0") if name})
    files: list[str] = []
    for name in names:
        _ensure_no_internal_symlink(repo, name)
        source = repo / name
        if source.is_dir():
            raise gate.GateError(f"不支持仓库内的目录或子模块条目：{name}")
        if source.is_file():
            try:
                source.resolve().relative_to(repo_resolved)
            except ValueError:
                raise gate.GateError(f"文件路径解析到了仓库目录之外：{name}") from None
            files.append(name)
    return files


def verify_workspace_snapshot(repo: Path, expected_hashes: dict[str, str], stage: str) -> None:
    """核对工作区当前文件集合与字节摘要和副本一致，防止复制或校验期间被并发编辑拼装。"""
    current = list_workspace_files(repo)
    expected_keys = set(expected_hashes)
    current_keys = set(current)
    if current_keys != expected_keys:
        added = sorted(current_keys - expected_keys)
        removed = sorted(expected_keys - current_keys)
        parts = []
        if added:
            parts.append("新增 " + ", ".join(added[:5]))
        if removed:
            parts.append("删除 " + ", ".join(removed[:5]))
        raise gate.GateError(f"{stage}工作区文件集合发生变化（{'；'.join(parts)}），副本与工作区不一致，无法给出结论。")
    for name in current:
        try:
            digest = gate.sha256_file(repo / name)
        except OSError as error:
            raise gate.GateError(f"{stage}无法读取工作区文件 {name}：{error}") from None
        if digest != expected_hashes[name]:
            raise gate.GateError(f"{stage}工作区文件字节发生变化（{name}），副本与工作区不一致，无法给出结论。")


def copy_sources(repo: Path, scratch: Path) -> dict[str, str]:
    """把工作区内容复制到校验副本，返回「相对路径 → SHA-256」并立即复核一致性。"""
    files = list_workspace_files(repo)
    if not files:
        raise gate.GateError("仓库里没有可校验的文件。")
    copied: dict[str, str] = {}
    try:
        for name in files:
            source = repo / name
            target = scratch / name
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(source, target)
            copied[name] = gate.sha256_file(target)
    except OSError as error:
        raise gate.GateError(f"无法把仓库文件复制到校验副本 {scratch}：{error}") from None
    verify_workspace_snapshot(repo, copied, stage="复制完成后")
    return copied


def solution_projects(solution: Path) -> list[str]:
    """解决方案里的工程文件（相对解决方案目录的 posix 路径），拒绝重复工程登记。"""
    text = solution.read_text(encoding="utf-8-sig")
    projects = [gate.posix(name) for name in SOLUTION_ROW.findall(text)]
    if not projects:
        raise gate.GateError(f"{solution.name} 里没有工程，无法核对覆盖范围。")
    seen: set[str] = set()
    for name in projects:
        if name in seen:
            raise gate.GateError(f"{solution.name} 重复登记了工程：{name}。")
        seen.add(name)
        if not (solution.parent / name).is_file():
            raise gate.GateError(f"解决方案引用的工程不存在：{name}。")
    return projects


def _query_sdk_version(dotnet: str, cwd: Path, env: dict) -> str:
    code, output = run(dotnet, ["--version"], cwd, env)
    text = gate.strip_ansi(output).strip()
    if code != 0 or not text:
        raise gate.GateError(f"在 {cwd} 查询 dotnet --version 失败（退出码 {code}）：{text[-400:]}")
    return text.splitlines()[-1].strip()


def sync_sdk_context(dotnet: str, repo: Path, scratch_root: Path, scratch_repo: Path, env: dict) -> str:
    """确认原树与临时副本使用相同的 .NET SDK 版本；若原树受上级 global.json 影响，在副本外层同步锁定。"""
    repo_sdk = _query_sdk_version(dotnet, repo, env)
    scratch_sdk = _query_sdk_version(dotnet, scratch_repo, env)
    if repo_sdk != scratch_sdk:
        if (repo / "global.json").is_file():
            raise gate.GateError(f"副本与原树 SDK 版本不一致（原树 {repo_sdk}，副本 {scratch_sdk}）。")
        # 放在 scratch_root（scratch_repo 的上级目录），既匹配原树上级 global.json 的作用方式，又不污染副本源码树。
        (scratch_root / "global.json").write_text(
            json.dumps({"sdk": {"version": repo_sdk, "rollForward": "disable"}}, ensure_ascii=False) + "\n",
            encoding="utf-8",
        )
        synced = _query_sdk_version(dotnet, scratch_repo, env)
        if synced != repo_sdk:
            raise gate.GateError(f"无法在临时副本匹配原树的 .NET SDK 版本（原树 {repo_sdk}，副本 {synced}）。")
    return repo_sdk


def _extract_compile_files(
    root: Path,
    entries: list[dict],
    intermediate_rel: str,
    copied_hashes: dict[str, str],
    package_prefixes: list[str] = (),
) -> set[str]:
    """把回执或 MSBuild 的 Compile 项归并为仓内非中间目录源码集合；放行还原闭包内的 NuGet 包文件，拒绝仓外及未入副本项。"""
    root_resolved = root.resolve()
    files: set[str] = set()
    for entry in entries:
        raw = str(entry.get("FullPath") or entry.get("path") or entry.get("include") or entry.get("Identity") or "").strip()
        if not raw:
            raise gate.GateError("遇到空的 Compile 项，无法核对覆盖范围。")
        candidate = Path(raw)
        if not candidate.is_absolute():
            candidate = root / candidate
        normalized = Path(os.path.normpath(str(candidate)))
        norm_posix = gate.posix(normalized)
        if package_prefixes and any(norm_posix.startswith(prefix) for prefix in package_prefixes):
            continue
        try:
            rel = gate.posix(normalized.relative_to(root_resolved))
        except ValueError:
            raise gate.GateError(f"不支持仓库之外的 Compile 项：{raw}") from None
        if intermediate_rel and (rel == intermediate_rel or rel.startswith(intermediate_rel + "/")):
            if rel in copied_hashes:
                raise gate.GateError(f"不支持位于中间产物目录的源码 Compile 项：{rel}")
            continue
        if rel not in copied_hashes:
            raise gate.GateError(f"编译项未进入校验副本（可能被忽略、已删除或不在工作区中）：{rel}")
        files.add(rel)
    return files


def load_audit_expected(
    repo: Path,
    audit_dir: Path,
    projects: list[str],
    base: Path,
    copied_hashes: dict[str, str],
) -> dict[str, set[str]]:
    """从本轮 Release x64 审计构建回执读取各工程权威 Compile 集合，并核对构建元信息与回执摘要。"""
    meta, build_code, _ = gate.load_build_meta(audit_dir)
    if build_code != 0:
        raise gate.GateError(f"审计构建未成功（退出码 {build_code}），无法作为空白格式校验的受检集合。")
    context = gate.BuildContext.from_meta(meta)
    if context.mode != "strict" or context.configuration != CONFIGURATION or context.artifacts:
        raise gate.GateError("空白格式校验只能消费严格 Release x64 审计构建的回执。")
    manifests, _, extra = gate.load_receipts(audit_dir, str(meta["nonce"]), meta)
    if extra:
        raise gate.GateError(f"审计目录包含未登记工程的构建回执：{', '.join(extra)}")
    expected_project_paths = {gate.posix(base / p) for p in projects}
    receipt_project_paths = {gate.posix(m["project"]["path"]) for m in manifests.values()}
    if receipt_project_paths != expected_project_paths:
        raise gate.GateError("审计回执里的工程集合与当前解决方案不一致。")

    expected: dict[str, set[str]] = {}
    for name, receipt in manifests.items():
        proj = receipt["project"]
        if proj.get("configuration") != CONFIGURATION or proj.get("platform") != PLATFORM:
            raise gate.GateError(f"工程 {name} 的回执配置不是 {CONFIGURATION} {PLATFORM}。")
        assets = gate.load_assets(repo, receipt)
        package_prefixes = gate.package_dir_prefixes(assets)
        intermediate_rel = gate.posix(proj.get("intermediate_output_path") or "").rstrip("/")
        expected[name] = _extract_compile_files(
            repo, receipt["items"]["Compile"], intermediate_rel, copied_hashes, package_prefixes
        )
    return expected


def project_facts(
    dotnet: str,
    project: Path,
    env: dict,
    scratch_repo: Path,
    copied_hashes: dict[str, str],
) -> tuple[str, set[str], str]:
    """在已还原副本里按 Release x64 求值工程，返回（MSBuildProjectName，仓内 Compile 集合，中间目录相对路径）。"""
    code, output = run(
        dotnet,
        [
            "msbuild",
            project.name,
            "-getItem:Compile",
            "-getProperty:MSBuildProjectName,IntermediateOutputPath",
            f"-p:Configuration={CONFIGURATION}",
            f"-p:Platform={PLATFORM}",
            "-nologo",
        ],
        project.parent,
        env,
    )
    if code != 0:
        raise gate.GateError(
            f"工程 {gate.rel_path(scratch_repo, project)} 按 {CONFIGURATION} {PLATFORM} 求值失败（退出码 {code}）："
            + gate.strip_ansi(output).strip()[-600:]
        )
    start = output.find("{")
    try:
        data = json.JSONDecoder().raw_decode(output[start:])[0]
        props = data["Properties"]
        name = str(props["MSBuildProjectName"])
        raw_inter = str(props.get("IntermediateOutputPath") or "").strip()
        inter_path = Path(os.path.normpath(str((project.parent / raw_inter) if raw_inter else (project.parent / "obj"))))
        inter_rel = gate.posix(inter_path.relative_to(scratch_repo.resolve())).rstrip("/")
        assets_path = project.parent / "obj/project.assets.json"
        package_prefixes: list[str] = []
        if assets_path.is_file():
            assets = json.loads(assets_path.read_text(encoding="utf-8"))
            if isinstance(assets, dict) and isinstance(assets.get("targets"), dict) and isinstance(assets.get("packageFolders"), dict):
                package_prefixes = gate.package_dir_prefixes(assets)
        compile_files = _extract_compile_files(
            scratch_repo, data["Items"].get("Compile", []), inter_rel, copied_hashes, package_prefixes
        )
        return name, compile_files, inter_rel
    except (ValueError, KeyError, TypeError) as error:
        raise gate.GateError(f"无法解析 {project.name} 的 msbuild -getItem:Compile 输出（{type(error).__name__}）。") from None


def same_path(left: str, right: Path) -> bool:
    if os.path.normpath(left) == os.path.normpath(str(right)):
        return True
    try:
        return os.path.samefile(left, right)
    except OSError:
        return False


def check_coverage(repo: Path, output: str, facts: dict[str, int]) -> str:
    """退出 0 之后确认「全部工程已按 Release x64 装载并绑根配置」；返回汇总行。"""
    workspace = WORKSPACE.search(output)
    if not workspace:
        raise gate.GateError("dotnet format 的输出里没有工作区记录，无法核对覆盖范围。")
    root = os.path.normpath(workspace[1])
    sources: dict[str, set[str]] = {}
    for name, path in CONFIG_SOURCE.findall(output):
        sources.setdefault(name, set()).add(path)
    missing = sorted(set(facts) - set(sources))
    extra = sorted(set(sources) - set(facts))
    if missing or extra:
        raise gate.GateError(
            "空白格式校验没有覆盖解决方案的全部工程："
            + ("未装载 " + "、".join(missing) if missing else "")
            + ("；多出 " + "、".join(extra) if extra else "")
            + "。"
        )
    for name in sorted(sources):
        if not any(same_path(path, repo / ".editorconfig") for path in sources[name]):
            raise gate.GateError(f"工程 {name} 没有绑定仓库根目录的 .editorconfig。")
        for path in sources[name]:
            relative = os.path.relpath(os.path.normpath(path), root)
            if relative.startswith(".."):
                continue
            relative = gate.posix(relative)
            if INTERMEDIATE.search(relative) and not RELEASE_INTERMEDIATE.search(relative):
                raise gate.GateError(
                    f"工程 {name} 按 {CONFIGURATION} {PLATFORM} 以外的配置装载（配置来源 {gate.rel_path(repo, path)}）。"
                )
    formatted = FORMATTED.search(output)
    if not formatted:
        raise gate.GateError("dotnet format 的输出里没有受检文件数记录，无法核对覆盖范围。")
    total, expected = int(formatted[2]), sum(facts.values())
    if total < expected:
        raise gate.GateError(
            f"dotnet format 只核对了 {total} 个文件，少于解决方案 {CONFIGURATION} {PLATFORM} 编译项的总数 {expected} 个：有源文件没有被核对。"
        )
    return f"  {len(facts)} 个工程按 {CONFIGURATION} {PLATFORM} 装载，受检 {total} 个文件，不少于解决方案编译项 {expected} 个。"


def _parse_root_editorconfig_file_rules(editorconfig: Path) -> dict[str, str]:
    """读取根 .editorconfig 的 [*] / [*.cs] 文件级规则，供已登记豁免生成文件核对。"""
    if not editorconfig.is_file():
        raise gate.GateError(f"缺少仓库根目录 {editorconfig.name}，无法核对生成文件规则。")
    rules: dict[str, str] = {}
    section = ""
    for raw in editorconfig.read_text(encoding="utf-8-sig").splitlines():
        line = raw.strip()
        if not line or line.startswith(("#", ";")):
            continue
        if line.startswith("[") and line.endswith("]"):
            section = line
            continue
        if section in ("[*]", "[*.cs]") and "=" in line:
            key, _, val = line.partition("=")
            key = key.strip().lower()
            val = val.split("#", 1)[0].split(";", 1)[0].strip().lower()
            if key in ("charset", "end_of_line", "insert_final_newline"):
                rules[key] = val
    for required_key, expected_val in (("charset", "utf-8"), ("end_of_line", "lf"), ("insert_final_newline", "true")):
        if rules.get(required_key) != expected_val:
            raise gate.GateError(
                f"根目录 .editorconfig 的 {required_key} 为 {rules.get(required_key)!r}（预期 {expected_val!r}），无法按已登记规则核对生成文件。"
            )
    return rules


def check_exempt_files(scratch_repo: Path, exempt_files: list[str]) -> list[dict]:
    """对显式豁免 Roslyn 语法排版的生成文件，仍按根 .editorconfig 强制核对编码、换行符与文件末换行。"""
    if not exempt_files:
        return []
    _parse_root_editorconfig_file_rules(scratch_repo / ".editorconfig")
    violations: list[dict] = []
    for rel in exempt_files:
        raw = (scratch_repo / rel).read_bytes()
        if raw.startswith((codecs.BOM_UTF8, codecs.BOM_UTF16_LE, codecs.BOM_UTF16_BE, codecs.BOM_UTF32_LE, codecs.BOM_UTF32_BE)):
            violations.append({"file": rel, "line": 1, "column": 1, "id": "ENCODING", "message": "Fix file encoding."})
            continue
        try:
            text = raw.decode("utf-8")
        except UnicodeDecodeError:
            violations.append({"file": rel, "line": 1, "column": 1, "id": "ENCODING", "message": "Fix file encoding."})
            continue
        cr_index = text.find("\r")
        if cr_index >= 0:
            prefix = text[:cr_index]
            line_no = prefix.count("\n") + 1
            col_no = len(prefix.rsplit("\n", 1)[-1]) + 1
            violations.append({"file": rel, "line": line_no, "column": col_no, "id": "ENDOFLINE", "message": "Fix line endings."})
        if len(raw) > 0 and not raw.endswith(b"\n"):
            lines = text.split("\n")
            violations.append(
                {
                    "file": rel,
                    "line": len(lines),
                    "column": len(lines[-1]) + 1,
                    "id": "FINALNEWLINE",
                    "message": "Fix final newline. Insert '\\n'.",
                }
            )
    return violations


def parse_format_report(report_path: Path, scratch_repo: Path) -> list[dict]:
    """解析 dotnet format --report JSON，返回仓库相对路径的违规列表。"""
    try:
        data = json.loads(report_path.read_text(encoding="utf-8"))
    except (OSError, ValueError) as error:
        raise gate.GateError(f"无法读取格式化器报告 {report_path}：{error}") from None
    if not isinstance(data, list):
        raise gate.GateError(f"格式化器报告结构无效（应为数组）：{report_path}")
    root_resolved = scratch_repo.resolve()
    violations: list[dict] = []
    for entry in data:
        if not isinstance(entry, dict) or not isinstance(entry.get("FilePath"), str):
            raise gate.GateError(f"格式化器报告条目缺少 FilePath：{report_path}")
        changes = entry.get("FileChanges")
        if not isinstance(changes, list) or not changes:
            raise gate.GateError(f"格式化器报告条目缺少 FileChanges：{entry.get('FilePath')}")
        file_path = Path(os.path.normpath(entry["FilePath"]))
        try:
            rel = gate.posix(file_path.resolve().relative_to(root_resolved))
        except ValueError:
            raise gate.GateError(f"格式化器报告包含副本之外的路径：{entry['FilePath']}") from None
        for change in changes:
            if not isinstance(change, dict):
                raise gate.GateError(f"格式化器报告 FileChanges 结构无效：{rel}")
            violations.append(
                {
                    "file": rel,
                    "line": int(change.get("LineNumber") or 1),
                    "column": int(change.get("CharNumber") or 1),
                    "id": str(change.get("DiagnosticId") or "WHITESPACE"),
                    "message": str(change.get("FormatDescription") or "Fix whitespace formatting."),
                }
            )
    return violations


def _stdout_violations(output: str, scratch_repo: Path) -> list[dict]:
    root_resolved = scratch_repo.resolve()
    violations: list[dict] = []
    for match in VIOLATION.finditer(output):
        raw_file = match["file"]
        candidate = Path(os.path.normpath(raw_file))
        try:
            rel = gate.posix(candidate.resolve().relative_to(root_resolved))
        except ValueError:
            rel = gate.posix(raw_file)
        violations.append(
            {
                "file": rel,
                "line": int(match["line"]),
                "column": int(match["column"]),
                "id": match["id"],
                "message": match["message"],
            }
        )
    return violations


def rewrite_scratch_paths(text: str, scratch_repo: Path, repo: Path) -> str:
    """仅按路径边界把副本前缀换写成原仓库前缀，避免局部前缀误匹配或提前篡改原始输出。"""
    scratch_str = gate.posix(scratch_repo)
    repo_str = gate.posix(repo)
    pattern = re.compile(r"(?<![^\s'\"(\[])" + re.escape(scratch_str) + r"(?=$|[/\s'\"):])")
    return pattern.sub(lambda _: repo_str, text)


def _write_evidence(evidence: Path, header: str, body: str) -> None:
    try:
        evidence.parent.mkdir(parents=True, exist_ok=True)
        evidence.write_text(f"{header}\n{body}", encoding="utf-8")
    except OSError as error:
        raise gate.GateError(f"证据写入失败：{evidence}：{error}") from None


def _record_failure_evidence(evidence: Path, repo: Path, scratch_repo: Path | None, reason: str, body: str = "") -> None:
    rendered = rewrite_scratch_paths(body, scratch_repo, repo) if (scratch_repo is not None and body) else body
    _write_evidence(evidence, f"# 空白格式校验未完成：{reason}", rendered)


def _format_violation_lines(violations: list[dict]) -> str:
    return "\n".join(
        f"{v['file']}({v['line']},{v['column']}): error {v['id']}: {v['message']}"
        for v in violations
    )


def _cleanup_scratch(scratch_root: Path, *, already_failing: bool) -> None:
    if not scratch_root.exists():
        return
    try:
        shutil.rmtree(scratch_root)
    except OSError as error:
        message = f"无法清理临时校验目录 {scratch_root}：{error}"
        if already_failing:
            gate.say(f"空白格式门禁：{message}")
        else:
            raise gate.GateError(message) from None


def run_gate(repo: Path, args) -> int:
    solution = Path(args.solution)
    if not solution.is_absolute():
        solution = repo / solution
    try:
        solution = solution.resolve()
        solution.relative_to(repo)
    except ValueError:
        raise gate.GateError(f"解决方案 {gate.rel_path(repo, solution)} 不在仓库目录里。") from None
    if not solution.is_file():
        raise gate.GateError(f"找不到解决方案 {gate.rel_path(repo, solution)}。")
    projects = solution_projects(solution)

    dotnet = args.dotnet or gate.find_dotnet()
    if not os.path.isabs(dotnet) and (repo / dotnet).is_file():
        # 相对路径优先按仓库根目录解析；不存在时再交由以副本工作目录为 cwd 的子进程按 PATH 解析。
        dotnet = str((repo / dotnet).resolve())

    evidence = Path(args.evidence)
    if not evidence.is_absolute():
        evidence = repo / evidence
    audit_dir = Path(args.audit_dir).resolve() if args.audit_dir else None

    env = formatter_environment()
    base = solution.parent.relative_to(repo)
    scratch_root = Path(tempfile.mkdtemp(prefix="lv6-format-")).resolve()
    scratch_repo = scratch_root / "repo"
    scratch_repo.mkdir()
    failing = True
    try:
        try:
            copied_hashes = copy_sources(repo, scratch_repo)
        except gate.GateError as error:
            _record_failure_evidence(evidence, repo, None, str(error), error.partial_output)
            raise

        copied = len(copied_hashes)
        audit_expected: dict[str, set[str]] | None = None
        if audit_dir is not None:
            try:
                audit_expected = load_audit_expected(repo, audit_dir, projects, base, copied_hashes)
            except gate.GateError as error:
                _record_failure_evidence(evidence, repo, None, str(error), error.partial_output)
                raise

        try:
            sdk_version = sync_sdk_context(dotnet, repo, scratch_root, scratch_repo, env)
        except gate.GateError as error:
            _record_failure_evidence(evidence, repo, scratch_repo, str(error), error.partial_output)
            raise

        source_note = "回执+副本还原" if audit_expected is not None else "副本还原"
        gate.say(
            f"  ▸ dotnet format whitespace {solution.name} --verify-no-changes（{CONFIGURATION} {PLATFORM}，"
            f"SDK {sdk_version}，{source_note}校验 {copied} 个文件，工作区不动）"
        )

        # 在副本内还原，使基于 obj/project.assets.json 与 NuGet 目标的条件编译项与真实构建一致。
        restore_error: str | None = None
        try:
            restore_code, restore_out = run(
                dotnet,
                ["restore", solution.name, f"-p:Platform={PLATFORM}", *gate.BUILD_ARGUMENTS],
                scratch_repo / base,
                env,
            )
            if restore_code != 0:
                tail = gate.strip_ansi(restore_out).strip()[-600:]
                restore_error = f"临时副本还原失败（退出码 {restore_code}）：{tail}"
        except gate.GateError as error:
            _record_failure_evidence(evidence, repo, scratch_repo, str(error), error.partial_output)
            raise

        report1 = scratch_root / "pass1-report.json"
        # 先在无法从 msbuild 求值前排除各工程默认 obj 目录与显式豁免文件；求值后再交叉核对。
        project_dirs = sorted({gate.posix((base / p).parent) for p in projects})
        exclude_targets = [f"{d}/obj/**" for d in project_dirs] + sorted(EXEMPT_GENERATED_FILES)
        exclude_args: list[str] = []
        for item in exclude_targets:
            rel_from_base = gate.posix(os.path.relpath(scratch_repo / item, scratch_repo / base))
            exclude_args.extend(["--exclude", rel_from_base])

        try:
            code, output = run(
                dotnet,
                [
                    "format",
                    "whitespace",
                    solution.name,
                    "--verify-no-changes",
                    "--no-restore",
                    "--include-generated",
                    *exclude_args,
                    "--report",
                    str(report1),
                    "-v",
                    "d",
                ],
                scratch_repo / base,
                env,
            )
        except gate.GateError as error:
            _record_failure_evidence(evidence, repo, scratch_repo, str(error), error.partial_output)
            raise

        where = gate.rel_path(repo, evidence)
        rewritten = rewrite_scratch_paths(output, scratch_repo, repo)
        header = (
            f"# 空白格式校验：副本取自 git ls-files -co --exclude-standard，共 {copied} 个文件；"
            f"SDK {sdk_version}；下列输出里的副本路径 {gate.posix(scratch_repo)}（已删除）已换写成仓库路径。"
        )

        # Pass 1 报告解析在副本原路径上进行，不依赖字符串替换后的文本。
        report1_violations: list[dict] = []
        if report1.is_file():
            report1_violations = parse_format_report(report1, scratch_repo)
        stdout_violations = _stdout_violations(output, scratch_repo)
        pass1_violations = report1_violations if report1.is_file() else stdout_violations

        if LOAD_WARNING in output:
            _write_evidence(evidence, header, rewritten)
            loaded = {name for name, _ in CONFIG_SOURCE.findall(output)}
            names = ", ".join(sorted(loaded))
            raise gate.GateError(
                "dotnet format 装载工作区时遇到警告，无法确认解决方案的工程都被完整核对（完整输出见本轮证据 "
                + where
                + "）。报告了配置来源的工程："
                + (names or "无")
            )
        if restore_error is not None:
            _write_evidence(evidence, f"# {restore_error}\n{header}", rewritten)
            raise gate.GateError(restore_error)
        if pass1_violations and code == 0:
            _write_evidence(evidence, header, rewritten)
            raise gate.GateError(
                f"dotnet format 报告了 {len(pass1_violations)} 条格式问题却退出 0，结论自相矛盾，按没能完成处理（证据 {where}）。"
            )
        if not COMPLETE.search(output):
            _write_evidence(evidence, header, rewritten)
            hint = "；输出不是英文，区域设置没有生效" if CJK.search(output) else ""
            raise gate.GateError(f"dotnet format 没有跑完：退出码 {code}，没有完成记录{hint}（完整输出见本轮证据 {where}）。")
        if code != 0 and not (code == 2 and pass1_violations):
            _write_evidence(evidence, header, rewritten)
            raise gate.GateError(
                f"dotnet format 退出码 {code} 与输出不符（有完成记录，格式问题 {len(pass1_violations)} 条），按没能完成处理（证据 {where}）。"
            )

        evaluated: dict[str, set[str]] = {}
        seen_proj_paths: dict[str, str] = {}
        try:
            for rel_proj in projects:
                project_name, compile_files, _ = project_facts(dotnet, scratch_repo / base / rel_proj, env, scratch_repo, copied_hashes)
                if project_name in evaluated:
                    raise gate.GateError(f"不支持同名工程 {project_name}（{seen_proj_paths[project_name]} 与 {rel_proj}）。")
                seen_proj_paths[project_name] = rel_proj
                evaluated[project_name] = compile_files
        except gate.GateError as error:
            _record_failure_evidence(evidence, repo, scratch_repo, str(error), rewritten)
            raise

        if audit_expected is not None:
            if set(audit_expected) != set(evaluated):
                raise gate.GateError(
                    f"审计回执工程集合与副本求值不一致（回执：{sorted(audit_expected)}，副本：{sorted(evaluated)}）。"
                )
            for proj_name in sorted(audit_expected):
                missing_in_copy = sorted(audit_expected[proj_name] - evaluated[proj_name])
                extra_in_copy = sorted(evaluated[proj_name] - audit_expected[proj_name])
                if missing_in_copy or extra_in_copy:
                    detail = []
                    if missing_in_copy:
                        detail.append(f"副本缺少 {', '.join(missing_in_copy[:5])}")
                    if extra_in_copy:
                        detail.append(f"副本多出 {', '.join(extra_in_copy[:5])}")
                    raise gate.GateError(f"工程 {proj_name} 的受检编译项与真实审计回执不一致（{'；'.join(detail)}）。")
            expected_by_project = audit_expected
        else:
            expected_by_project = evaluated

        expected_counts = {name: len(files) for name, files in expected_by_project.items()}
        try:
            summary = check_coverage(scratch_repo, output, expected_counts)
        except gate.GateError as error:
            _record_failure_evidence(evidence, repo, scratch_repo, str(error), rewritten)
            raise

        all_expected = set().union(*expected_by_project.values())
        exempt_files = sorted(all_expected & EXEMPT_GENERATED_FILES)
        must_check = sorted(all_expected - EXEMPT_GENERATED_FILES)

        try:
            exempt_violations = check_exempt_files(scratch_repo, exempt_files)
        except gate.GateError as error:
            _record_failure_evidence(evidence, repo, scratch_repo, str(error), rewritten)
            raise

        # 第二轮逐文件覆写探测：证明每一个必须校验的文件确实被格式化器处理并触发 FINALNEWLINE。
        pass1_files = {v["file"] for v in pass1_violations}
        unproven = [rel for rel in must_check if rel not in pass1_files]
        if unproven:
            for rel in unproven:
                target = scratch_repo / rel
                probed = target.read_bytes().rstrip(b"\r\n")
                if not probed:
                    probed = b"// format probe"
                target.write_bytes(probed)
            report2 = scratch_root / "pass2-probe-report.json"
            try:
                probe_code, probe_output = run(
                    dotnet,
                    [
                        "format",
                        "whitespace",
                        solution.name,
                        "--verify-no-changes",
                        "--no-restore",
                        "--include-generated",
                        *exclude_args,
                        "--report",
                        str(report2),
                        "-v",
                        "n",
                    ],
                    scratch_repo / base,
                    env,
                )
            except gate.GateError as error:
                _record_failure_evidence(evidence, repo, scratch_repo, f"逐文件覆盖探测失败：{error}", error.partial_output or rewritten)
                raise
            if LOAD_WARNING in probe_output or not COMPLETE.search(probe_output) or probe_code not in (0, 2):
                msg = f"逐文件覆盖探测运行异常（退出码 {probe_code}）。"
                _record_failure_evidence(evidence, repo, scratch_repo, msg, rewritten + "\n" + probe_output)
                raise gate.GateError(msg)
            if not report2.is_file():
                msg = "逐文件覆盖探测未生成格式化器报告，无法确认逐文件覆盖。"
                _record_failure_evidence(evidence, repo, scratch_repo, msg, rewritten + "\n" + probe_output)
                raise gate.GateError(msg)
            probe_violations = parse_format_report(report2, scratch_repo)
            pass2_files = {v["file"] for v in probe_violations}
            missing_proof = sorted(set(unproven) - pass2_files)
            if missing_proof:
                msg = (
                    f"空白格式校验无法确认以下 {len(missing_proof)} 个文件已被格式化器核对"
                    f"（可能被静默跳过或局部 .editorconfig 关闭规则）：{', '.join(missing_proof[:10])}"
                    + ("……" if len(missing_proof) > 10 else "")
                )
                _record_failure_evidence(evidence, repo, scratch_repo, msg, rewritten)
                raise gate.GateError(msg)

        # 给出结论前再次核对工作区字节与输入集合未变。
        try:
            verify_workspace_snapshot(repo, copied_hashes, stage="校验结束前")
        except gate.GateError as error:
            _record_failure_evidence(evidence, repo, scratch_repo, str(error), rewritten)
            raise

        all_violations = sorted(
            [*pass1_violations, *exempt_violations],
            key=lambda item: (item["file"], item["line"], item["column"], item["id"]),
        )
        evidence_body = rewritten
        if all_violations and (report1.is_file() or exempt_violations):
            evidence_body = rewritten.rstrip("\n") + "\n\n# 逐条违规明细：\n" + _format_violation_lines(all_violations) + "\n"
        _write_evidence(evidence, header, evidence_body)

        proof_line = f"  已逐文件核对 {len(must_check)} 个编译源码（含生成代码配置）及 {len(exempt_files)} 个已登记生成文件。"
        if all_violations:
            files = {v["file"] for v in all_violations}
            gate.say(
                f"空白格式校验未通过：{len(files)} 个文件不符合 .editorconfig 的空白或文件格式规则"
                f"（完整输出见本轮证据 {where}）。"
            )
            for v in all_violations[:200]:
                gate.say(f"  {v['file']}({v['line']},{v['column']}): error {v['id']}: {v['message']}")
            if len(all_violations) > 200:
                gate.say(f"  ……另有 {len(all_violations) - 200} 条，见证据。")
            gate.say(
                f"  修复：在仓库根目录运行 Configuration={CONFIGURATION} Platform={PLATFORM} "
                f"dotnet format whitespace {solution.name}（不带 --verify-no-changes，与构建错峰）。"
            )
            gate.say(summary)
            gate.say(proof_line)
            gate.say(FAILED)
            failing = False
            return gate.EXIT_DRIFT

        gate.say(summary)
        gate.say(proof_line)
        gate.say(f"  证据：{where}")
        gate.say(PASSED)
        failing = False
        return gate.EXIT_OK
    finally:
        _cleanup_scratch(scratch_root, already_failing=failing)


def main(argv=None) -> int:
    parser = argparse.ArgumentParser(description="空白与文件格式门禁")
    parser.add_argument("--repo", type=Path, default=Path(__file__).resolve().parent.parent)
    parser.add_argument("--solution", default=gate.SOLUTION)
    parser.add_argument("--dotnet")
    parser.add_argument("--audit-dir")
    parser.add_argument("--evidence", default="artifacts/format/dotnet-format.txt")
    args = parser.parse_args(argv)

    def _on_sigterm(signum, _frame):
        raise gate.GateError(f"收到信号 {signum}，已终止空白格式校验并清理临时副本。", 128 + signum)

    previous_sigterm = signal.getsignal(signal.SIGTERM)
    signal.signal(signal.SIGTERM, _on_sigterm)
    try:
        return run_gate(args.repo.resolve(), args)
    except KeyboardInterrupt:
        gate.say("空白格式门禁：收到中断信号，已终止格式化器进程组并清理临时副本。")
        return 130
    except gate.GateError as error:
        gate.say(f"空白格式门禁：{error}")
        return error.exit_code
    except (OSError, ValueError, KeyError, TypeError, IndexError) as error:
        gate.say(f"格式校验的证据或环境无效（{type(error).__name__}）：{error}")
        return gate.EXIT_INFRA
    finally:
        signal.signal(signal.SIGTERM, previous_sigterm)


if __name__ == "__main__":
    sys.exit(main())
