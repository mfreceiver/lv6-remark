#!/usr/bin/env python3
"""架构边界与后续诊断静态门禁的公共设施（D129）。

这里只放与具体规则无关的部分：退出码约定、仓库相对路径、工作区锁、dotnet 调用、自动还原、
静态审计工具（分析器 + MSBuild 任务）的构建、带 Audit.targets 钩子的解决方案构建、
构建回执（.receipt.json）与 SARIF v2.1 的读取和完整性校验。

退出码约定（失败关闭）：
  0  通过；
  1  违规或基线漂移（基线之外的新增、已登记条目失效）；
  2  基础设施问题：dotnet 缺失、自动还原或构建失败、回执或 SARIF 缺失/损坏/缺心跳、基线缺失或损坏、命令行错误。
"""

from __future__ import annotations

import codecs
import hashlib
import json
import os
import re
import secrets
import shutil
import subprocess
import sys
import tempfile
import time
import unicodedata
from collections import defaultdict
from dataclasses import dataclass
from pathlib import Path, PureWindowsPath

EXIT_OK = 0
EXIT_DRIFT = 1
EXIT_INFRA = 2

SOLUTION = "lv6-remark.sln"
# 工程名 → 工程文件（仓库相对路径）。顺序即解决方案里的依赖顺序。
PROJECTS = {
    "Lv6.Remark.App": "src/Lv6.Remark.App/Lv6.Remark.App.csproj",
    "Lv6.Remark": "src/Lv6.Remark/Lv6.Remark.csproj",
    "Lv6.Remark.Tiff": "src/Lv6.Remark.Tiff/Lv6.Remark.Tiff.csproj",
    "Lv6.Remark.Tests": "tests/Lv6.Remark.Tests/Lv6.Remark.Tests.csproj",
    "Lv6.Remark.Tiff.Tests": "tests/Lv6.Remark.Tiff.Tests/Lv6.Remark.Tiff.Tests.csproj",
}
PROJECT_NAMES = tuple(PROJECTS)
LAYERED_PROJECT = "Lv6.Remark"

TOOL_DIR = "tools/Lv6.Remark.StaticAudit"
TOOL_NAME = "Lv6.Remark.StaticAudit"
TOOL_PROJECT = TOOL_DIR + "/Lv6.Remark.StaticAudit.csproj"
TOOL_TFM = "netstandard2.0"
TOOL_ASSEMBLY = TOOL_DIR + f"/bin/Release/{TOOL_TFM}/Lv6.Remark.StaticAudit.dll"
TOOL_DEPS = TOOL_DIR + f"/bin/Release/{TOOL_TFM}/Lv6.Remark.StaticAudit.deps.json"
AUDIT_TARGETS = TOOL_DIR + "/Audit.targets"

RECEIPT_SCHEMA = "lv6-remark.build-audit"
RECEIPT_VERSION = 6
HEARTBEAT_SCHEMA = "lv6-remark.audit-heartbeat/1"
HEARTBEAT_ID = "LV6A000"
FACT_ID = "LV6B001"
BUILD_META_SCHEMA = "lv6-remark.audit-build/3"

FACT_ROOT_REL = "src/Lv6.Remark"
PRESENTATION_ROOT_REL = "src/Lv6.Remark/Presentation"

# 子进程默认超时秒数（环境变量 LV6_STATIC_GATE_TIMEOUT 覆写）。
DEFAULT_SUBPROCESS_TIMEOUT = 600

# SDK 默认注入的告警开关：不属于任何人的抑制。
SDK_DEFAULT_NOWARN = frozenset({"1701", "1702", "8002"})
SDK_DEFAULT_WARNINGS_AS_ERRORS = frozenset({"NU1605", "SYSLIB0011"})

# 还原输入：内容变化才需要重新还原。缺失的文件按不存在处理（仓库根目前没有这些文件）。
_RESTORE_INPUT_OPTIONAL = ("global.json", "nuget.config", "NuGet.Config", "packages.lock.json")
_RESTORE_INPUT_SKIP_DIRS = {"bin", "obj", "artifacts", ".git", ".vs"}
RESTORE_STAMP = "src/Lv6.Remark/obj/.lv6-static-restore.sha256"

BUILD_ARGUMENTS = ("-tl:off", "-v:minimal", "-nologo")


class GateError(Exception):
    """带着约定退出码中止门禁。"""

    def __init__(self, message: str, exit_code: int = EXIT_INFRA, *, partial_output: str = ""):
        super().__init__(message)
        self.exit_code = exit_code
        self.partial_output = partial_output


def say(message: str = "") -> None:
    print(message, flush=True)


def posix(path: str | os.PathLike[str]) -> str:
    return os.fspath(path).replace("\\", "/")


def rel_path(repo: Path, path: str | os.PathLike[str]) -> str:
    """仓库相对 posix 路径；仓库之外的文件保留绝对路径（去掉结尾斜杠）。"""
    text = posix(path)
    if text.endswith("/"):
        text = text[:-1]
    candidate = Path(text)
    if not candidate.is_absolute():
        candidate = repo / candidate
    resolved = os.path.normpath(str(candidate))
    try:
        relative = os.path.relpath(resolved, str(repo))
    except ValueError:
        return posix(resolved)
    if relative.startswith(".."):
        return posix(resolved)
    return posix(relative)


def display_path(text: str) -> str:
    """把绝对路径的盘符或用户目录前缀去掉，仅用于终端展示。"""
    return text


def normalize_diag_text(text: str) -> str:
    """诊断指纹与清单比对前的文本规范化：NFC、统一换行、去尾部空白。"""
    text = unicodedata.normalize("NFC", text).replace("\r\n", "\n").replace("\r", "\n")
    return text.strip()


def sha1_text(text: str) -> str:
    return hashlib.sha1(text.encode("utf-8")).hexdigest()


def sha256_file(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        for chunk in iter(lambda: handle.read(1 << 16), b""):
            digest.update(chunk)
    return digest.hexdigest()


def sha256_text(text: str) -> str:
    return hashlib.sha256(text.encode("utf-8")).hexdigest()


def require_sha256(value, what: str) -> str:
    if not isinstance(value, str) or not re.fullmatch(r"[0-9a-f]{64}", value) or value == "0" * 64:
        raise GateError(f"{what} 缺失或不是有效的 sha256。")
    return value


def strip_ansi(text: str) -> str:
    import re

    return re.sub(r"\x1b\[[0-9;]*[A-Za-z]", "", text)


# ---------------------------------------------------------------- 基线文件


BASELINE_HINT = "基线只收不放，缺失时请从版本库恢复，或确认后用 --write-baseline --force 重新生成。"
RECEIPT_HINT = "构建回执由本轮带 Audit.targets 的构建产出；缺失或损坏说明钩子没有运行、被覆盖或产物被清理，检查无法继续。"
SARIF_HINT = "SARIF 事实由编译器在 CoreCompile 内运行 Lv6AuditAnalyzer 产出；缺失或损坏说明分析器没有运行或输出被改写，检查无法继续。"


def read_json(path: Path, what: str, hint: str = BASELINE_HINT):
    """读取 JSON；缺失或语法非法一律按基础设施错误（退出 2）处理，绝不静默重建。"""
    if not path.is_file():
        raise GateError(f"{what}缺失：{path}。{hint}")
    try:
        return json.loads(path.read_text(encoding="utf-8"))
    except (OSError, ValueError) as error:
        raise GateError(f"{what}不是合法 JSON：{path}（{error.__class__.__name__}: {error}）") from None


def require_schema(data, schema: str, version: int, what: str) -> dict:
    """只做结构与类型校验（退出 2），不检查其中登记的文件是否存在。"""
    if not isinstance(data, dict):
        raise GateError(f"{what}结构不对：顶层应为对象。")
    if data.get("schema") != schema:
        raise GateError(f"{what}schema 不是 {schema}：实际为 {data.get('schema')!r}。")
    if type(data.get("version")) is not int or data["version"] != version:
        raise GateError(f"{what}版本不是 {version}：实际为 {data.get('version')!r}（脚本已升级时请按文档重新登记）。")
    return data


def require_sections(data: dict, sections: tuple[str, ...], what: str) -> None:
    for name in sections:
        if name not in data:
            raise GateError(f"{what}缺少字段 {name!r}。")
        if not isinstance(data[name], list):
            raise GateError(f"{what}字段 {name!r} 应为数组。")


def write_json(path: Path, data) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(data, ensure_ascii=False, indent=2, sort_keys=False) + "\n", encoding="utf-8")


def git_head(repo: Path) -> str:
    try:
        result = subprocess.run(
            ["git", "rev-parse", "--short=12", "HEAD"],
            cwd=str(repo),
            capture_output=True,
            text=True,
            timeout=10,
        )
    except (OSError, subprocess.SubprocessError):
        return "unknown"
    return result.stdout.strip() or "unknown"


def utc_now() -> str:
    return time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime())


# ---------------------------------------------------------------- dotnet


def find_dotnet() -> str:
    found = shutil.which("dotnet")
    if not found:
        raise GateError("找不到 dotnet：静态门禁需要 .NET SDK（请安装 SDK 或修正 PATH）。")
    return found


def build_env() -> dict:
    env = dict(os.environ)
    env["DOTNET_CLI_UI_LANGUAGE"] = "en"
    env.setdefault("DOTNET_NOLOGO", "1")
    env.setdefault("DOTNET_SKIP_FIRST_TIME_EXPERIENCE", "1")
    return env


def run_command(
    args: list[str],
    cwd: Path,
    echo: bool = True,
    log: Path | None = None,
    timeout: int | None = None,
) -> tuple[int, str]:
    """使用门禁构建环境执行命令，按超时终止进程组，可选保留日志。"""
    return _run_command(args, cwd, echo, log, timeout, build_env())


def _run_command(args, cwd, echo, log, timeout, env) -> tuple[int, str]:
    """运行子进程，输出转给终端（门禁用 tee 留证）并可选落盘；返回（退出码, 合并输出）。

    子进程自带超时（默认 600 秒，环境变量 LV6_STATIC_GATE_TIMEOUT 覆写）：超时即连同它拉起的
    整个进程组一起终止，并按基础设施错误退出 2，门禁不会无限挂起。
    """
    limit = subprocess_timeout() if timeout is None else timeout
    try:
        with subprocess.Popen(
            args,
            cwd=str(cwd),
            env=env,
            stdout=subprocess.PIPE,
            stderr=subprocess.STDOUT,
            text=True,
            errors="replace",
            start_new_session=True,
        ) as process:
            try:
                output, _ = process.communicate(timeout=limit)
            except subprocess.TimeoutExpired as error:
                _kill_process_group(process)
                partial = error.stdout or ""
                if isinstance(partial, bytes):
                    partial = partial.decode("utf-8", errors="replace")
                cleaned = strip_ansi(partial or "")
                tail = cleaned.strip()[-1200:]
                if tail:
                    say(tail)
                raise GateError(
                    f"子进程超时：超过 {limit} 秒未结束，已终止（环境变量 LV6_STATIC_GATE_TIMEOUT 可调整）：{' '.join(args[:4])}",
                    partial_output=cleaned,
                ) from None
            except BaseException:
                _kill_process_group(process)
                raise
    except OSError as error:
        raise GateError(f"无法执行 {args[0]}：{error}") from None
    output = strip_ansi(output or "")
    if log is not None:
        log.parent.mkdir(parents=True, exist_ok=True)
        log.write_text(output, encoding="utf-8")
        log.with_suffix(".exit").write_text(f"{process.returncode}\n", encoding="utf-8")
    if echo and output.strip():
        say(output.rstrip("\n"))
    return process.returncode, output


def subprocess_timeout() -> int:
    """子进程超时秒数：默认 600；环境变量 LV6_STATIC_GATE_TIMEOUT 必须是正整数，否则按命令行错误退出 2。"""
    raw = os.environ.get("LV6_STATIC_GATE_TIMEOUT", "").strip()
    if not raw:
        return DEFAULT_SUBPROCESS_TIMEOUT
    try:
        value = int(raw)
    except ValueError:
        value = 0
    if value <= 0:
        raise GateError(f"环境变量 LV6_STATIC_GATE_TIMEOUT 必须是正整数秒数，实际为 {raw!r}。")
    return value


def _kill_process_group(process: subprocess.Popen) -> None:
    """终止子进程及其整个进程组（dotnet build 会拉起常驻的 MSBuild 节点进程）。"""
    import signal

    try:
        os.killpg(process.pid, signal.SIGKILL)
    except OSError:
        try:
            process.kill()
        except OSError:
            pass
    try:
        process.wait(timeout=30)
    except subprocess.TimeoutExpired:
        pass
    # 确认进程组内没有仍在内核退出的子孙进程，防止主进程清理临时目录后被重建。
    for _ in range(100):
        try:
            os.killpg(process.pid, 0)
        except OSError:
            break
        time.sleep(0.02)


def dotnet_sdk_version(dotnet: str, repo: Path) -> str:
    code, output = run_command([dotnet, "--version"], cwd=repo, echo=False)
    if code != 0 or not output.strip():
        raise GateError(f"dotnet --version 失败（退出码 {code}）：{output.strip()[:300]}")
    return output.strip().splitlines()[-1].strip()


# ---------------------------------------------------------------- 自动还原


def _iter_repo_files(repo: Path, suffixes: tuple[str, ...]):
    for root, dirs, files in os.walk(repo):
        dirs[:] = sorted(d for d in dirs if d not in _RESTORE_INPUT_SKIP_DIRS)
        for name in sorted(files):
            if name.endswith(suffixes):
                yield Path(root) / name


def restore_inputs(repo: Path) -> list[Path]:
    """还原输入：解决方案、src/ 与 tests/ 的工程文件、仓内 MSBuild 文件，以及可选的配置文件。"""
    inputs: list[Path] = []
    if (repo / SOLUTION).is_file():
        inputs.append(repo / SOLUTION)
    inputs.extend(sorted((repo / "src").rglob("*.csproj")))
    inputs.extend(sorted((repo / "tests").rglob("*.csproj")))
    for path in _iter_repo_files(repo, (".props", ".targets")):
        rel = rel_path(repo, path)
        if rel.startswith(TOOL_DIR + "/"):
            continue
        inputs.append(path)
    for name in _RESTORE_INPUT_OPTIONAL:
        path = repo / name
        if path.is_file():
            inputs.append(path)
    # 去重并保持稳定顺序。
    seen: set[str] = set()
    unique: list[Path] = []
    for path in inputs:
        key = rel_path(repo, path)
        if key not in seen:
            seen.add(key)
            unique.append(path)
    return unique


def _assets_state(repo: Path, files: dict[str, Path], check_structure: bool) -> tuple[bool, str, float, list[Path]]:
    """返回（全部存在且 JSON 合法, 问题描述, 最旧的 assets 修改时间, 内容不是合法 JSON 的 assets 文件）。"""
    oldest = float("inf")
    broken: list[Path] = []
    problems: list[str] = []
    for name, path in files.items():
        if not path.is_file():
            problems.append(f"{name} 缺少 {rel_path(repo, path)}")
            continue
        try:
            assets = json.loads(path.read_text(encoding="utf-8"))
            if check_structure and (not isinstance(assets, dict) or
                    not all(isinstance(assets.get(key), dict) for key in ("targets", "libraries", "project", "packageFolders"))):
                raise ValueError("损坏的 NuGet 资产结构")
        except ValueError:
            broken.append(path)
            problems.append(f"{name} 的 {rel_path(repo, path)} 不是合法 JSON")
            continue
        except OSError as error:
            problems.append(f"{name} 的 {rel_path(repo, path)} 无法读取（{error}）")
            continue
        oldest = min(oldest, path.stat().st_mtime)
    return not problems, "；".join(problems), oldest, broken


def _input_digest(inputs: list[Path], repo: Path) -> str:
    digest = hashlib.sha256()
    for path in inputs:
        digest.update(rel_path(repo, path).encode("utf-8"))
        digest.update(b"\0")
        digest.update(sha256_file(path).encode("ascii"))
        digest.update(b"\0")
    return digest.hexdigest()


INFRA_ERROR_PREFIXES = ("MSB", "NU", "NETSDK")
_SOURCE_ERROR = re.compile(r"\.cs\(\d+,\d+(?:,\d+,\d+)?\)\s*:\s*error\s+([a-z][a-z0-9_]*)\s*:", re.I)
# 两类有直接构建图证据的违规：NuGet 的项目引用遍历遇环，或产品库触发 xUnit 的可执行测试项目检查。
_RESTORE_CYCLE = re.compile(r'[/\\]NuGet\.targets\(\d+,\d+\):\s*error MSB4006:.*"_GenerateRestoreProjectPathWalk".*\[.*\.csproj\]', re.I)
_PRODUCT_XUNIT_ERROR = re.compile(r"[/\\]xunit\.v3[^/\\]*\.targets\(\d+,\d+\):\s*error\s*:\s*xUnit\.net v3 test projects must be executable\b.*\[.*[/\\]src[/\\].*\.csproj\]", re.I)


def failure_is_content(output: str) -> str | None:
    """构建或还原失败时判断是不是仓库内容的问题：是则返回首条错误行（按退出 1 报），否则返回 None（基础设施错误，退出 2）。"""
    for line in output.splitlines():
        match = _SOURCE_ERROR.search(line)
        if match and not match[1].upper().startswith(INFRA_ERROR_PREFIXES):
            return line.strip()
        if _RESTORE_CYCLE.search(line) or _PRODUCT_XUNIT_ERROR.search(line):
            return line.strip()
    return None


def response_violations(receipt: dict) -> list[str]:
    name = receipt["project"]["name"]
    messages = []
    declared = receipt["properties"]["CompilerResponseFile"].strip()
    if declared:
        messages.append(f"{name}：禁止配置 CompilerResponseFile（{declared}）")
    for raw in receipt["project"]["csc_command_line_args"]:
        arg = raw.strip('"')
        if arg.startswith("@"):
            messages.append(f"{name}：禁止在编译命令行使用响应文件 {arg}")
    return messages


def raise_build_failure(output: str, code: int, what: str, nonce: str | None = None) -> None:
    """构建/还原失败时的统一出口：源码编译错误与结构性构建图错误退出 1，SDK、网络、磁盘等基础设施错误退出 2。"""
    if nonce:
        if "AuditReceiptWriteFailed" in output:
            raise GateError(f"{what} 未取得编译回调证据：{output[-1200:]}")
        disabled = re.search(rf"lv6-audit disabled: {re.escape(nonce)} (\S+) SkipAnalyzers(?: (RunAnalyzers=\S*) (RunAnalyzersDuringBuild=\S*))?", output)
        if disabled:
            details = " ".join(value for value in disabled.groups()[1:] if value)
            raise GateError(f"{disabled[1]}：关闭了分析器（SkipAnalyzers {details}）", EXIT_DRIFT)
        marked = re.search(rf"^\s*lv6-audit response: {re.escape(nonce)} (\S+) (.+)$", output, re.MULTILINE)
        if marked:
            raise GateError(f"{marked[1]}：禁止配置 CompilerResponseFile（{marked[2]}）", EXIT_DRIFT)
    first = failure_is_content(output)
    if first is not None:
        raise GateError(
            f"{what}失败（退出码 {code}）：仓库自身的构建输入有错误。首条错误：{first[:400]}",
            exit_code=EXIT_DRIFT,
        )
    tail = strip_ansi(output or "").strip()[-1200:]
    detail = f"输出结尾：{tail}" if tail else "没有输出。"
    raise GateError(f"{what}失败（退出码 {code}），无法取得构建期输入。{detail}", exit_code=EXIT_INFRA)


def restore_if_needed(repo: Path, dotnet: str) -> None:
    """只在严格审计的资产缺损或还原输入内容变化时还原解决方案。"""
    assets = {name: repo / Path(path).parent / "obj/project.assets.json" for name, path in PROJECTS.items()}
    _restore_graph(repo, dotnet, SOLUTION, ("-p:Platform=x64",), repo / RESTORE_STAMP,
                   assets, lambda: restore_inputs(repo), recommended=False)


def _restore_graph(repo, dotnet, target, build_args, stamp, assets, get_inputs, *, recommended):
    ok, problem, oldest, broken = _assets_state(repo, assets, recommended)
    if ok:
        inputs = get_inputs()
        newest = max(path.stat().st_mtime for path in inputs)
        # Recommended 独占的图总有内容戳，可识别还原输入回填旧时间戳的情况。
        if not recommended and newest <= oldest:
            return
        digest = _input_digest(inputs, repo)
        if stamp.is_file() and stamp.read_text(encoding="utf-8").strip() == digest:
            return
        reason = "还原输入内容已变化（" + ", ".join(rel_path(repo, path) for path in inputs if path.stat().st_mtime > oldest)[:200] + "）"
    else:
        for path in broken:
            # dotnet restore 读到残缺的 assets 文件会直接报错退出（NuGet 不会自愈）：这份 obj/ 下的中间产物只能删掉重新生成。
            path.unlink()
            say(f"  还原：{rel_path(repo, path)} 内容损坏，已删除，等待重新生成")
        reason = problem

    say(f"  还原：{reason}，执行 dotnet restore {target}")
    code, text = run_command(
        [dotnet, "restore", target, *build_args, *BUILD_ARGUMENTS],
        cwd=repo,
        echo=True,
    )
    if code != 0:
        raise_build_failure(text, code, "自动还原")
    ok, problem, _, _ = _assets_state(repo, assets, recommended)
    if not ok:
        raise GateError(f"自动还原后资产仍不可用：{problem}。")
    stamp.parent.mkdir(parents=True, exist_ok=True)
    stamp.write_text(_input_digest(get_inputs(), repo) + "\n", encoding="utf-8")


# ---------------------------------------------------------------- 静态审计工具


def ensure_workspace_lock(repo: Path, argv: list[str], script: Path) -> None:
    """独立调用时把自身包进与 build/check.sh 同一把工作区锁 artifacts/.workspace.lock。
    已在持锁进程里（如 build/check.sh 或外层锁启动的子进程）直接返回；锁被别处占用时排队等锁。
    """
    report = repo / "build/check-report.py"
    if not report.is_file():
        return
    lockfile = repo / "artifacts/.workspace.lock"
    lockfile.parent.mkdir(parents=True, exist_ok=True)
    held = subprocess.run([sys.executable, str(report), "lock-held", str(lockfile)], check=False)
    if held.returncode == 0:
        return
    result = subprocess.run(
        [sys.executable, str(report), "lock", "--wait", "--owner", "check", str(lockfile), "--",
         sys.executable, str(script), *argv],
        check=False,
    )
    code = result.returncode
    sys.exit(code if code >= 0 else 128 - code)


def _tool_inputs(repo: Path) -> list[Path]:
    tool_dir = repo / TOOL_DIR
    inputs = [repo / TOOL_PROJECT, repo / AUDIT_TARGETS, tool_dir / "Directory.Build.targets"]
    inputs.extend(sorted(tool_dir.glob("*.cs")))
    for extra in (".editorconfig", "AnalyzerReleases.Shipped.md", "AnalyzerReleases.Unshipped.md"):
        if (tool_dir / extra).is_file():
            inputs.append(tool_dir / extra)
    for name in ("Directory.Build.props", "Directory.Packages.props"):
        if (repo / name).is_file():
            inputs.append(repo / name)
    assets = tool_dir / "obj/project.assets.json"
    if assets.is_file():
        inputs.append(assets)
    return inputs


@dataclass(frozen=True)
class BuildContext:
    """调用方授权的单 TFM SDK 布局。工具始终严格。"""
    mode: str = "strict"
    configuration: str = "Release"
    artifacts: str = ""

    def __post_init__(self):
        if (self.mode not in ("strict", "recommended") or self.configuration not in ("Release", "Debug")
                or not isinstance(self.artifacts, str) or bool(self.artifacts) != (self.mode == "recommended")
                or self.artifacts and (self.configuration != "Release" or not Path(self.artifacts).is_absolute()
                                       or str(Path(self.artifacts).resolve()) != self.artifacts)):
            raise GateError("审计构建语境不支持。")

    def recommended(self, name):
        return self.mode == "recommended" and name != TOOL_NAME

    def arguments(self, name):
        flags = [f"-p:Lv6AuditMode={self.mode}"]
        if self.artifacts:
            flags.append(f"-p:ArtifactsPath={self.artifacts}")
        if self.recommended(name):
            flags.extend(["-p:AnalysisMode=Recommended", "-p:EnforceCodeStyleInBuild=true"])
        return flags

    def tool_output(self, repo):
        if self.artifacts:
            return Path(self.artifacts) / "bin" / TOOL_NAME / "release"
        return repo / TOOL_DIR / "bin" / self.configuration / TOOL_TFM

    def base(self, repo, name):
        if self.artifacts:
            return Path(self.artifacts) / "obj" / name
        return (repo / (TOOL_PROJECT if name == TOOL_NAME else PROJECTS[name])).parent / "obj"

    def middle(self, repo, name):
        base = self.base(repo, name)
        if self.artifacts:
            return base / self.configuration.lower()
        if name == TOOL_NAME:
            return base / self.configuration / TOOL_TFM
        return base / "x64" / self.configuration / "net10.0"

    @classmethod
    def from_meta(cls, meta):
        raw = meta.get("context")
        if not isinstance(raw, dict) or set(raw) != {"mode", "configuration", "artifacts"}:
            raise GateError("构建元信息缺少有效语境。")
        return cls(**raw)


def build_static_audit_tool(repo: Path, dotnet: str, audit_dir: Path, nonce: str,
                            log: Path | None = None, echo: bool = True, *, context: BuildContext = BuildContext(), build_args: tuple = ()) -> tuple[Path, Path]:
    """带 Audit.targets 构建工具工程：始终执行 --no-incremental 与 -nr:false，使工具自身也产出本轮回执，
    然后把编译出的分析器程序集复制到本轮独享的暂存路径，供解决方案构建加载。
    """
    output = context.tool_output(repo) / (TOOL_NAME + ".dll")
    audit_dir.mkdir(parents=True, exist_ok=True)
    log_path = log or (audit_dir / "audit-tool-build.txt")
    arguments = [
        dotnet, "build", TOOL_PROJECT,
        "-c", context.configuration, *context.arguments(TOOL_NAME),
        "--no-incremental",
        "-nr:false",
        "-p:TreatWarningsAsErrors=true",
        f"-p:CustomAfterDirectoryBuildTargets={repo / AUDIT_TARGETS}",
        f"-p:Lv6AuditNonce={nonce}",
        f"-p:Lv6AuditDir={audit_dir}",
        f"-p:Lv6AuditRepositoryRoot={repo}",
        # 工具工程自身的构建：被它顺带编出的依赖工程不属于审计对象，钩子对它们不生效。
        "-p:Lv6AuditScope=tool",
        *build_args,
        *BUILD_ARGUMENTS,
    ]
    code, text = run_command(arguments, cwd=repo, echo=echo, log=log_path)
    if code != 0:
        raise_build_failure(text, code, f"静态审计工具编译（日志：{log_path}）", nonce)
    receipt_path = audit_dir / f"{TOOL_NAME}.{TOOL_TFM}.receipt.json"
    receipt = validate_receipt(read_json(receipt_path, "工具工程回执", RECEIPT_HINT), receipt_path, TOOL_NAME, nonce)
    if violations := response_violations(receipt):
        raise GateError("\n".join(f"[硬规则·编译器输入] {text}" for text in violations), EXIT_DRIFT)
    if not output.is_file():
        raise GateError(f"静态审计工具编译成功但没有产出程序集 {output}（日志：{log_path}）。")
    if not re.search(r"^\s*0 Warning\(s\)", text, re.MULTILINE) or not re.search(r"^\s*0 Error\(s\)", text, re.MULTILINE):
        raise GateError(f"静态审计工具构建摘要不是 0 警告 0 错误（日志：{log_path}）。")
    staged = audit_dir / ".analyzer"
    staged.mkdir(parents=True, exist_ok=True)
    staged_dll = staged / output.name
    shutil.copy2(output, staged_dll)
    return staged_dll, log_path


def new_audit_dir(repo: Path | None) -> Path:
    """审计输出目录：优先放在仓库 artifacts/ 下（与构建产物同盘、随工作树清理），否则用系统临时目录。"""
    base = None
    if repo is not None:
        candidate = repo / "artifacts"
        try:
            candidate.mkdir(parents=True, exist_ok=True)
            base = candidate
        except OSError:
            base = None
    return Path(tempfile.mkdtemp(prefix=".static-audit-", dir=base))


def run_audited_solution_build(repo: Path, dotnet: str, audit_dir: Path, nonce: str,
                               analyzer_dll: Path, log: Path | None = None,
                               context: BuildContext = BuildContext(),
                               echo: bool = True, *, build_args: tuple = ()) -> tuple[int, str, dict]:
    """带 Audit.targets 钩子做 Release x64 --no-incremental 构建，产出各工程 .receipt.json 与 .sarif。"""
    arguments = [
        dotnet, "build", SOLUTION,
        "-c", context.configuration, *context.arguments(LAYERED_PROJECT),
        "-p:Lv6AuditScope=solution",
        "-p:Platform=x64",
        f"-p:TreatWarningsAsErrors={'true' if context.mode == 'strict' else 'false'}",
        "--no-incremental",
        "-p:ProvideCommandLineArgs=true",
        f"-p:CustomAfterDirectoryBuildTargets={repo / AUDIT_TARGETS}",
        f"-p:Lv6AuditNonce={nonce}",
        f"-p:Lv6AuditDir={audit_dir}",
        f"-p:Lv6AuditRepositoryRoot={repo}",
        f"-p:Lv6AuditAssemblyFile={analyzer_dll}",
        *build_args,
        *BUILD_ARGUMENTS,
    ]
    log_path = log or (audit_dir / "build.txt")
    started = utc_now()
    code, output = run_command(arguments, cwd=repo, echo=echo, log=log_path)
    meta = {
        "schema": BUILD_META_SCHEMA,
        "context": vars(context),
        "nonce": nonce,
        "started_at_utc": started,
        "exit_code": code,
        "log": log_path.name,
        "analyzer_assembly": rel_path(repo, analyzer_dll),
        "receipt_sha256": {path.name: sha256_file(path) for path in sorted(audit_dir.glob("*.receipt.json"))},
    }
    write_json(audit_dir / "build.json", meta)
    return code, output, meta


RECOMMENDED_ROOT = Path("artifacts/recommended")
RECOMMENDED_TOOL = RECOMMENDED_ROOT / "bin" / TOOL_NAME / "release" / (TOOL_NAME + ".dll")
RECOMMENDED_PROPERTIES = dict(AnalysisMode="Recommended", EnforceCodeStyleInBuild="true", TreatWarningsAsErrors="false")


def run_recommended_build(repo: Path, dotnet: str, audit: Path, nonce: str) -> tuple[int, str, dict]:
    """在独立中间/输出根还原两张工程图，执行真实工具构建及 Recommended 解决方案构建。"""
    root = repo / RECOMMENDED_ROOT
    args = (f"-p:ArtifactsPath={root}",)
    stamp = Path(RESTORE_STAMP).name

    def tool_inputs():
        tool = repo / TOOL_DIR
        inputs = [p for p in restore_inputs(repo) if p.suffix not in (".csproj", ".sln")]
        return inputs + [repo / TOOL_PROJECT, *sorted(tool.glob("*.props")), *sorted(tool.glob("*.targets"))]

    solution_assets = {name: root / "obj" / name / "project.assets.json" for name in PROJECTS}
    _restore_graph(repo, dotnet, SOLUTION, ("-p:Platform=x64", *args), root / "obj" / LAYERED_PROJECT / stamp,
                   solution_assets, lambda: restore_inputs(repo), recommended=True)
    tool_obj = root / "obj" / TOOL_NAME
    _restore_graph(repo, dotnet, TOOL_PROJECT, args, tool_obj / stamp,
                   {TOOL_NAME: tool_obj / "project.assets.json"}, tool_inputs, recommended=True)
    context = BuildContext(mode="recommended", artifacts=str(root.resolve()))
    dll, _ = build_static_audit_tool(repo, dotnet, audit, nonce, echo=False, context=context,
        build_args=("--no-restore", "-p:CopyLocalLockFileAssemblies=true"))
    return run_audited_solution_build(repo, dotnet, audit, nonce, dll, context=context, echo=False,
        build_args=("--no-restore", "-p:EmitCompilerGeneratedFiles=true"))


def load_build_meta(audit_dir: Path) -> tuple[dict, int, str]:
    """读取审计目录里的构建元信息与构建日志；缺失或损坏退出 2。"""
    if not audit_dir.is_dir():
        raise GateError(f"审计目录不存在：{audit_dir}")
    meta = read_json(audit_dir / "build.json", "审计构建元信息", RECEIPT_HINT)
    if not isinstance(meta, dict) or meta.get("schema") != BUILD_META_SCHEMA:
        raise GateError(f"审计构建元信息 schema 不符：{audit_dir / 'build.json'}")
    BuildContext.from_meta(meta)
    nonce = meta.get("nonce")
    exit_code = meta.get("exit_code")
    log_name = meta.get("log")
    if not isinstance(nonce, str) or not nonce or not isinstance(exit_code, int) or isinstance(exit_code, bool):
        raise GateError(f"审计构建元信息缺少合法 nonce/exit_code：{audit_dir / 'build.json'}")
    if not isinstance(log_name, str) or not log_name:
        raise GateError(f"审计构建元信息缺少 log 路径：{audit_dir / 'build.json'}")
    log_path = audit_dir / log_name
    if not log_path.is_file():
        # check.sh 把 build.txt 写在 results/ 下，audit/ 在其子目录里。
        parent_log = audit_dir.parent / log_name
        if parent_log.is_file():
            log_path = parent_log
        else:
            raise GateError(f"审计构建日志缺失：{log_path}")
    try:
        output = strip_ansi(log_path.read_text(encoding="utf-8"))
    except OSError as error:
        raise GateError(f"无法读取审计构建日志 {log_path}：{error}") from None
    return meta, exit_code, output


PROJECTION_VERSION = 1
_LAYOUT_FIELDS = """Configuration Platform PlatformName BaseIntermediateOutputPath IntermediateOutputPath
AppendPlatformToOutputPath AppendTargetFrameworkToOutputPath AppendRuntimeIdentifierToOutputPath RuntimeIdentifier
ProjectAssetsFile MSBuildProjectExtensionsPath ArtifactsPath UseArtifactsOutput UseArtifactsIntermediateOutput
IncludeProjectNameInArtifactsPaths ArtifactsProjectName ArtifactsPivots CscToolPath CscToolExe RoslynTargetsPath
CSharpCoreTargetsPath MSBuildToolsPath EnableNETAnalyzers AuditMode""".split()


def validate_warning_options(value, label):
    if (not isinstance(value, dict) or set(value) != {"level", "general", "specific", "nullable"}
            or type(value["level"]) is not int or not 0 <= value["level"] <= 2147483647
            or value["general"] not in ("Error", "Default")
            or value["nullable"] not in ("Enable", "Disable", "Warnings", "Annotations")
            or not isinstance(value["specific"], dict)
            or any(not key or option not in ("Default", "Error", "Suppress") for key, option in value["specific"].items())):
        raise GateError(f"{label} 的 Roslyn 告警投影不完整。")


def validate_snapshot(data, name):
    project, props = data["project"], data["properties"]
    snap = data.get("snapshot")
    if (not isinstance(snap, dict) or snap.get("stage") != "TargetsTriggeredByCompilation"
            or snap.get("nonce") != data["nonce"] or snap.get("tfm") != project["target_framework"]
            or not isinstance(snap.get("project"), str) or not Path(snap["project"]).is_absolute()
            or not snap["project"].endswith("/" + project["path"])):
        raise GateError(f"{name} 配置快照缺失或令牌、工程、TFM 不符。")
    validate_warning_options(data.get("warning_options"), name)
    if not isinstance(data.get("explicit_lv6"), list) or any(not isinstance(v, str) for v in data["explicit_lv6"]):
        raise GateError(f"{name} 缺少显式 LV6 选项。")
    sdk = Path(project["sdk_root"])
    compiler = data.get("compiler")
    if (not isinstance(compiler, dict) or not isinstance(compiler.get("version"), str) or not compiler["version"]
            or not sdk.is_absolute() or sdk.name != project["sdk_version"] or str(sdk) != props["MSBuildToolsPath"]
            or props["CscToolPath"] or props["CscToolExe"]
            or os.path.normpath(props["RoslynTargetsPath"]) != str(sdk / "Roslyn")
            or os.path.normpath(props["CSharpCoreTargetsPath"]) != str(sdk / "Roslyn/Microsoft.CSharp.Core.targets")
            or compiler.get("parser") != str(sdk / "Microsoft.CodeAnalysis.CSharp.dll")
            or compiler.get("csc") != str(sdk / "Roslyn/bincore/csc.dll")):
        raise GateError(f"{name} 的 SDK 与编译器身份不符。")


def validate_receipt(data: dict, path: Path, expected_name: str, expected_nonce: str | None) -> dict:
    require_schema(data, RECEIPT_SCHEMA, RECEIPT_VERSION, f"工程 {expected_name} 的构建回执")
    nonce = data.get("nonce")
    if not isinstance(nonce, str) or not nonce:
        raise GateError(f"工程 {expected_name} 的构建回执缺少本轮令牌 nonce：{path}")
    if expected_nonce is not None and nonce != expected_nonce:
        raise GateError(f"工程 {expected_name} 的构建回执令牌不符（预期 {expected_nonce}，实际 {nonce}）：{path}")
    project = data.get("project")
    items = data.get("items")
    properties = data.get("properties")
    if not isinstance(project, dict) or not isinstance(items, dict) or not isinstance(properties, dict):
        raise GateError(f"工程 {expected_name} 的构建回执缺少 project/items/properties：{path}")
    if project.get("name") != expected_name:
        raise GateError(f"工程 {expected_name} 的构建回执自报工程名为 {project.get('name')!r}：{path}")
    required_items = {"ProjectReference", "_TransitiveProjectReferences", "_ResolvedProjectReferencePaths",
                      "PackageReference", "FrameworkReference", "Reference", "Using", "InternalsVisibleTo", "Compile",
                      "ReferencePathWithRefAssemblies", "ReferencePath", "EditorConfigFiles", "GlobalAnalyzerConfigFiles",
                      "Analyzer", "AdditionalFiles"}
    if missing := required_items - items.keys():
        raise GateError(f"工程 {expected_name} 的构建回执缺少项组 {sorted(missing)}。")
    for key in ("GeneratedMSBuildEditorConfigFile", "CompilerResponseFile", "NoWarn", "WarningsAsErrors", "WarningsNotAsErrors", "CodeAnalysisRuleSet",
                "ResolvedCodeAnalysisRuleSet", "RunAnalyzers", "RunAnalyzersDuringBuild", "SkipAnalyzers", *_LAYOUT_FIELDS, *CONFIG_PROPERTIES):
        if not isinstance(properties.get(key), str):
            raise GateError(f"工程 {expected_name} 的构建回执缺少字符串属性 {key}。")
    expected_path = TOOL_PROJECT if expected_name == TOOL_NAME else PROJECTS[expected_name]
    if project.get("path") != expected_path or project.get("directory") != posix(Path(expected_path).parent):
        raise GateError(f"工程 {expected_name} 的回执工程路径与登记不符。")
    for key in ("target_framework", "sdk_root", "sdk_version", "intermediate_output_path"):
        if not isinstance(project.get(key), str) or not project[key]:
            raise GateError(f"工程 {expected_name} 的构建回执缺少 {key}。")
    if expected_name != TOOL_NAME:
        require_sha256(data.get("sarif_sha256"), f"工程 {expected_name} 回执的 sarif_sha256")
    arguments = project.get("csc_command_line_args")
    if not isinstance(arguments, list) or not arguments or any(not isinstance(item, str) or not item for item in arguments):
        raise GateError(f"工程 {expected_name} 的构建回执缺少非空的编译器命令行 csc_command_line_args：{path}")
    seals = data.get("csc_config_inputs")
    if not isinstance(seals, list) or any(not isinstance(seal, dict) or not isinstance(seal.get("raw"), str)
                                          or not isinstance(seal.get("path"), str) or not seal["path"] for seal in seals):
        raise GateError(f"{expected_name}：缺少有效的 csc_config_inputs 路径及摘要记录。")
    validate_snapshot(data, expected_name)
    positions = {i: arg.partition(":")[2] for i, arg in enumerate(arguments)
                 if arg.startswith(("/", "-")) and arg[1:].lower().startswith("analyzerconfig:")}
    seen = {}
    for seal in seals:
        pos = seal.get("argv")
        if (type(pos) is not int or positions.get(pos) != seal["raw"] or type(seal.get("index")) is not int
                or seal["index"] != seen.get(pos, 0) or seen and pos < max(seen)):
            raise GateError(f"{expected_name}：配置实参展开位置不符。")
        seen[pos] = seal["index"] + 1
        require_sha256(seal.get("sha256"), f"{expected_name} 配置 {seal['raw']} 的摘要")
    if seen.keys() != positions.keys():
        raise GateError(f"{expected_name}：csc_config_inputs 与实际 Csc 实参不符。")
    for group in ("EditorConfigFiles", "GlobalAnalyzerConfigFiles"):
        entries = items[group]
        if not isinstance(entries, list) or any(not isinstance(entry, dict)
                or not isinstance(entry.get("path"), str) or not entry["path"]
                or not isinstance(entry.get("defining_project"), (str, type(None))) for entry in entries):
            raise GateError(f"{expected_name} 的回执配置项组 {group} 路径或定义方结构不符。")
    for item in items["EditorConfigFiles"]:
        require_sha256(item.get("sha256"), f"{expected_name} 配置项摘要")
    if project.get("compile_output_assembly_exists") is not True:
        raise GateError(f"工程 {expected_name} 的构建回执显示编译输出程序集未落盘：{path}")
    for group, entries in items.items():
        if not isinstance(entries, list) or any(
            not isinstance(entry, dict) or not isinstance(entry.get("metadata"), dict)
            or not isinstance(entry.get("include"), str) or "defining_project" not in entry for entry in entries
        ):
            raise GateError(f"工程 {expected_name} 的构建回执项组 {group!r} 结构不符。")
    return data


def load_receipts(audit_dir: Path, nonce: str, meta: dict) -> tuple[dict[str, dict], dict, list[str]]:
    """先验回执结构和本轮令牌，再用构建结束时的摘要绑定实际消费的字节。"""
    if meta.get("schema") != BUILD_META_SCHEMA or meta.get("nonce") != nonce:
        raise GateError("构建回执与元信息版本或轮次不符。")
    context = BuildContext.from_meta(meta)
    hashes = meta.get("receipt_sha256")
    if not isinstance(hashes, dict):
        raise GateError("构建元信息缺少 receipt_sha256。")
    staged = meta.get("analyzer_assembly")
    if not isinstance(staged, str) or not staged:
        raise GateError("构建元信息缺少本轮分析器路径。")

    manifests = {}
    extra = []
    paths = sorted(audit_dir.glob("*.receipt.json"))
    if {path.name for path in paths} != hashes.keys():
        raise GateError(f"审计目录里的构建回执清单与本轮登记不符：{audit_dir}")
    for path in paths:
        data, digest = read_hashed_json(path, "构建回执")
        project = data.get("project") if isinstance(data, dict) else None
        name = project.get("name") if isinstance(project, dict) else None
        if not isinstance(name, str) or not name or name in manifests:
            raise GateError(f"构建回执的工程名缺失或重复：{path}")
        if name in PROJECT_NAMES or name == TOOL_NAME:
            validate_receipt(data, path, name, nonce)
            if data["properties"]["AuditMode"] != context.mode or path.name != f"{name}.{data['project']['target_framework']}.receipt.json":
                raise GateError(f"{name} 的回执模式或文件身份不符。")
            if name != TOOL_NAME and data.get("analyzer_assembly") != staged:
                raise GateError(f"工程 {name} 的分析器挂载路径与本轮构建元信息不符。")
        else:
            extra.append(name)
        if digest != require_sha256(hashes.get(path.name), f"工程 {name} 的回执摘要"):
            raise GateError(f"工程 {name} 的回执摘要与构建结束时登记的摘要不一致。", EXIT_DRIFT)
        manifests[name] = data
    missing = (set(PROJECT_NAMES) | {TOOL_NAME}) - manifests.keys()
    if missing:
        raise GateError(f"审计目录里缺少构建回执：{sorted(missing)}")
    return {name: manifests[name] for name in PROJECT_NAMES}, manifests[TOOL_NAME], extra


def read_hashed_json(path: Path, what: str) -> tuple[dict, str]:
    try:
        raw = path.read_bytes()
        return json.loads(raw), hashlib.sha256(raw).hexdigest()
    except (OSError, ValueError) as error:
        raise GateError(f"{what}读取失败：{path}（{error}）。") from None


def read_sarif_evidence(path: Path, project_name: str, expected_nonce: str) -> tuple[dict, list[dict], str, dict]:
    """读取单个工程的 SARIF v2.1，返回心跳、事实、字节摘要及同一次解析的原始 run。

    任何损坏、缺心跳、多心跳、心跳令牌/工程名/schema 不符或分析器记录了扫描异常一律退出 2。
    """
    data, digest = read_hashed_json(path, f"工程 {project_name} 的 SARIF")
    if not isinstance(data, dict) or data.get("version") != "2.1.0":
        raise GateError(f"工程 {project_name} 的 SARIF 版本不是 2.1.0：{path}")
    runs = data.get("runs")
    if not isinstance(runs, list) or len(runs) != 1 or not isinstance(runs[0], dict):
        raise GateError(f"工程 {project_name} 的 SARIF runs 结构不符：{path}")
    results = runs[0].get("results")
    if not isinstance(results, list):
        raise GateError(f"工程 {project_name} 的 SARIF 缺少 results 数组：{path}")

    heartbeats: list[dict] = []
    facts: list[dict] = []
    for entry in results:
        if not isinstance(entry, dict):
            continue
        rule_id = entry.get("ruleId")
        props = entry.get("properties")
        custom = props.get("customProperties") if isinstance(props, dict) else None
        if rule_id == HEARTBEAT_ID:
            if not isinstance(custom, dict):
                raise GateError(f"工程 {project_name} 的心跳诊断缺少 customProperties：{path}")
            heartbeats.append(custom)
        elif rule_id == FACT_ID:
            if not isinstance(custom, dict):
                raise GateError(f"工程 {project_name} 的事实诊断缺少 customProperties：{path}")
            facts.append(custom)

    if len(heartbeats) != 1:
        raise GateError(
            f"工程 {project_name} 的 SARIF 心跳 {HEARTBEAT_ID} 出现 {len(heartbeats)} 条（应为 1 条）："
            f"分析器未运行或被卸载：{path}"
        )
    hb = heartbeats[0]
    if hb.get("schema") != HEARTBEAT_SCHEMA:
        raise GateError(f"工程 {project_name} 的心跳 schema 不符：{hb.get('schema')!r}")
    if hb.get("nonce") != expected_nonce:
        raise GateError(f"工程 {project_name} 的心跳令牌不符（预期 {expected_nonce}，实际 {hb.get('nonce')!r}）：{path}")
    if hb.get("project") != project_name:
        raise GateError(f"工程 {project_name} 的心跳自报工程名为 {hb.get('project')!r}：{path}")
    return hb, facts, digest, runs[0]


def parse_sarif(path: Path, project_name: str, expected_nonce: str) -> tuple[dict, list[dict], str]:
    hb, facts, digest, _ = read_sarif_evidence(path, project_name, expected_nonce)
    return hb, facts, digest


def heartbeat_json_list(hb: dict, key: str, project_name: str) -> list:
    raw = hb.get(key)
    if not isinstance(raw, str):
        raise GateError(f"工程 {project_name} 的心跳缺少 JSON 字符串字段 {key!r}。")
    try:
        parsed = json.loads(raw)
    except ValueError as error:
        raise GateError(f"工程 {project_name} 的心跳字段 {key!r} 不是合法 JSON：{error}") from None
    if not isinstance(parsed, list):
        raise GateError(f"工程 {project_name} 的心跳字段 {key!r} 不是 JSON 数组。")
    return parsed


def heartbeat_int(hb: dict, key: str, project_name: str) -> int:
    raw = hb.get(key)
    if isinstance(raw, int) and not isinstance(raw, bool):
        return raw
    if isinstance(raw, str):
        try:
            return int(raw)
        except ValueError:
            pass
    raise GateError(f"工程 {project_name} 的心跳字段 {key!r} 不是整数：{raw!r}")


def new_token() -> str:
    return secrets.token_hex(12)


def solution_projects(repo: Path) -> set[str]:
    """解析解决方案里登记的工程文件路径（仓库相对 posix 路径）。"""
    found: set[str] = set()
    path = repo / SOLUTION
    if not path.is_file():
        raise GateError(f"找不到解决方案：{path}")
    for line in path.read_text(encoding="utf-8-sig", errors="replace").splitlines():
        if not line.startswith("Project("):
            continue
        fields = [field.strip() for field in line.split('"')]
        if len(fields) >= 6 and "2150E333-8FDC-42A3-9474-1A3956D46DE8" not in fields[1].upper():
            # Project("{类型 GUID}") = "工程名", "工程文件路径", "{工程 GUID}"；解决方案文件夹（2150E333-…）不是工程。
            found.add(posix(fields[5]).replace("\\", "/"))
    return found


def manifest_item_path(repo: Path, entry: dict) -> str:
    """清单项的仓库相对路径：优先取任务写好的 path，其次把绝对路径转成仓库相对。"""
    path = entry.get("path") or entry.get("include") or ""
    return rel_path(repo, path)


def manifest_is_sdk_defined(repo: Path, manifest: dict, entry: dict) -> bool:
    """清单项是否由 SDK 自带文件定义（与仓库里任何人写的 props/targets/工程文件无关）。"""
    defining = posix(entry.get("defining_project") or "")
    sdk_root = posix(manifest["project"].get("sdk_root") or "").rstrip("/")
    return bool(sdk_root) and (defining == sdk_root or defining.startswith(sdk_root + "/"))


def manifest_item_names(entries: list[dict]) -> list[str]:
    return sorted({str(entry.get("include") or "") for entry in entries})


def resolve_compiler_path(raw, directory: str) -> str:
    """把编译器命令行上的路径按编译器的工作目录（工程目录）解析成规范绝对路径（响应文件、规则集都相对它）。"""
    text = str(raw).strip()
    if not text:
        return ""
    return os.path.normpath(text if os.path.isabs(text) else os.path.join(directory, text))


# ---------------------------------------------------------------- 构建日志里的审计轮次标记


BUILD_MARKER = re.compile(
    r"^\s*lv6-audit: nonce=(?P<nonce>\S+) project=(?P<project>\S+) tfm=(?P<tfm>\S+) sarif=(?P<sarif>.+?)\s*$",
    re.MULTILINE,
)


def check_build_log_markers(output: str, nonce: str) -> list[str]:
    """构建日志必须带着本轮的审计轮次标记：每个已登记工程恰好一条，不得混有别的轮次标记。
    返回日志里出现但未登记的工程名，由调用方按硬规则处理。"""
    seen: dict[str, int] = {}
    foreign: list[str] = []
    for match in BUILD_MARKER.finditer(output):
        if match["nonce"] != nonce:
            foreign.append(match.group(0).strip())
            continue
        seen[match["project"]] = seen.get(match["project"], 0) + 1
    if foreign:
        raise GateError(f"构建日志里混有别的轮次的审计标记，不是本轮的日志：{foreign[0]}")
    for name in PROJECT_NAMES:
        count = seen.get(name, 0)
        if count != 1:
            raise GateError(
                f"构建日志里工程 {name} 的审计轮次标记有 {count} 条（应为 1 条）：日志不是本轮带审计钩子的构建产出。"
            )
    return sorted(name for name in seen if name not in PROJECTS)


# ---------------------------------------------------------------- 同一轮 Csc 配置输入（边界门禁和诊断门禁共用）

CONFIG_PROPERTIES = ("AnalysisMode", "AnalysisLevel", "EnforceCodeStyleInBuild")
_OUTPUT_PARTS = {".git", ".vs", "bin", "obj", "artifacts"}
_MANAGED_TARGET = "Roslyn/Microsoft.Managed.Core.targets"
_NET_ANALYZERS = "Sdks/Microsoft.NET.Sdk/analyzers/build"
_FORMAT_KEYS = {"charset", "end_of_line", "indent_size", "indent_style", "insert_final_newline",
                "tab_width", "trim_trailing_whitespace"}
_SEVERITY = re.compile(r"(?:dotnet_diagnostic\.[^.\s]+|dotnet_analyzer_diagnostic(?:\.category-[^.\s]+)?)\.severity")
_LV6_KEY = re.compile(r"^\s*dotnet_diagnostic\.LV6\w*\.", re.I)


@dataclass(frozen=True)
class CompilerConfigPath:
    raw: str
    lexical: str
    host_path: Path | None


def compiler_config_path(raw: str, directory: Path) -> CompilerConfigPath:
    """词法身份用于匹配清单；保留宿主路径中的 .. 供实际来源检查。外盘符和 UNC 不拼到 POSIX 工程目录。"""
    value = raw[1:-1] if len(raw) >= 2 and raw[0] == raw[-1] == '"' else raw
    if not value.strip() or (os.name != "nt" and (PureWindowsPath(value).drive or value.startswith("\\"))):
        return CompilerConfigPath(raw, value, None)
    path = directory / value
    return CompilerConfigPath(raw, os.path.normpath(path), path)


def _parse_csc_args(repo: Path, manifest: dict, context: BuildContext) -> dict:
    project = manifest["project"]
    directory = repo / project["directory"]
    args = project["csc_command_line_args"]
    configs = []
    for seal in manifest["csc_config_inputs"]:
        raw = seal["raw"]
        plain = compiler_config_path(raw, directory)
        lexical = os.path.normpath(seal["path"])
        if plain.host_path is None or plain.lexical == lexical:
            configs.append(plain)
        elif any(c in raw for c in ',;') and not (raw.startswith('"') and raw.endswith('"') and raw.count('"') == 2):
            configs.append(CompilerConfigPath(raw, lexical, Path(seal["path"])))
        else:
            raise GateError(f"配置实参和解析路径不符：{raw}")
    sources, references, analyzers = set(), set(), set()
    warnings, forbidden = manifest["warning_options"], response_violations(manifest)
    noconfig = False
    name = project["name"]

    def path(value):
        return rel_path(repo, resolve_compiler_path(value.strip('"'), str(directory)))

    for arg in args:
        if arg.strip('"').startswith("@"):
            continue
        body = arg[1:] if arg.startswith(("/", "-")) else ""
        switch, separator, value = body.partition(":")
        switch = switch.lower()
        if switch in ("reference", "r") and separator:
            if "=" in value and not os.path.isabs(value.split("=", 1)[0]):
                value = value.split("=", 1)[1]
            references.add(path(value))
        elif switch in ("analyzer", "a") and separator:
            analyzers.add(path(value))
        elif switch == "ruleset" and separator:
            forbidden.append(f"{name}：命令行指定了规则集 {value}")
        elif switch in ("skipanalyzers", "skipanalyzers+"):
            forbidden.append(f"{name}：关闭了分析器（SkipAnalyzers）")
        elif switch == "noconfig" and not separator:
            noconfig = True
        elif not body or (arg.startswith("/") and not separator and (arg.endswith(".cs") or "/" in body)):
            sources.add(path(arg))
    props = manifest["properties"]
    for key in ("CodeAnalysisRuleSet", "ResolvedCodeAnalysisRuleSet"):
        if props[key].strip():
            forbidden.append(f"{name}：构建属性 {key} 非空（{props[key]}）")
    if props["SkipAnalyzers"].lower() == "true" or any(
        props[k].lower() == "false" for k in ("RunAnalyzers", "RunAnalyzersDuringBuild")
    ):
        forbidden.append(f"{name}：关闭了分析器（SkipAnalyzers）")
    for key in ("NoWarn", "WarningsAsErrors", "WarningsNotAsErrors"):
        forbidden.extend(f"{name}：MSBuild {key} 包含 {code}" for code in re.findall(r'(?i)(?:^|[;,\s"])((?:LV6)\w*)', props[key]))
    if not noconfig:
        forbidden.append(f"{name}：Csc 缺少 /noconfig")
    forbidden.extend(f"{name}：命令行包含 {code}" for code in manifest["explicit_lv6"])
    expected = "Default" if context.recommended(name) else "Error"
    if warnings["general"] != expected:
        forbidden.append(f"{name}：Csc 全局 /warnaserror 处置应为 {expected}")
    return {"sources": sources, "references": references, "analyzers": analyzers, "analyzer_configs": configs,
            "warnings": warnings, "violations": forbidden}


def load_assets(repo: Path, manifest: dict, *, context=BuildContext()) -> dict:
    project = manifest["project"]
    path = context.base(repo, project["name"]) / "project.assets.json"
    data = read_json(path, f"工程 {project['name']} 的 project.assets.json", RECEIPT_HINT)
    if not isinstance(data, dict) or not all(isinstance(data.get(k), dict) for k in ("targets", "packageFolders", "libraries")):
        raise GateError(f"工程 {project['name']} 的 project.assets.json 结构不符：{path}")
    project_data = data.get("project")
    if (not isinstance(project_data, dict) or not isinstance(project_data.get("restore"), dict)
            or project_data["restore"].get("projectPath") != str(repo / project["path"])
            or project["target_framework"] not in data["targets"]):
        raise GateError(f"{path} 与当前工程或 TFM 不符。")
    return data


def restored_packages(assets, tfm):
    names = {name for target, libs in assets["targets"].items() if target.split("/")[0] == tfm for name in libs}
    for name in sorted(names):
        library = assets["libraries"][name]
        if library["type"] == "package":
            yield name, library


def package_dir_prefixes(assets: dict) -> list[str]:
    """资产文件里每个包版本对应的目录前缀（全局包目录按「小写包名/版本」布局）。"""
    prefixes: set[str] = set()
    for target in assets["targets"].values():
        if not isinstance(target, dict):
            continue
        for key, entry in target.items():
            if not isinstance(entry, dict) or entry.get("Type") == "Project" or "/" not in key:
                continue
            package_id, version = key.rsplit("/", 1)
            for folder in assets["packageFolders"]:
                prefixes.add(f"{posix(folder)}{package_id.lower()}/{version}/")
    return sorted(prefixes)


def _exact_file(path, root, relative):
    """核对词法身份和物理身份；已登记的文件名不能链接到同根内另一项或根外文件。"""
    return path == root / relative and path.resolve() == root.resolve() / relative


def package_config_identity(path: Path, definitions: set, assets: dict, tfm: str) -> str | None:
    for folder_name in assets["packageFolders"]:
        folder = Path(folder_name)
        if not path.is_relative_to(folder):
            continue
        for name, lib in restored_packages(assets, tfm):
            package = Path(lib["path"])
            if package.as_posix().lower() != name.lower() or len(package.parts) != 2 or ".." in package.parts:
                continue
            root = folder / package
            if not path.is_relative_to(root) or root.resolve() != folder.resolve() / package:
                continue
            sub = path.relative_to(root)
            files = set(lib["files"])
            if sub.as_posix() not in files or not _exact_file(path, root, sub):
                continue
            if definitions and all(d.is_relative_to(root) and d.suffix.lower() in (".props", ".targets")
                                   and d.relative_to(root).as_posix() in files and _exact_file(d, root, d.relative_to(root))
                                   and d.is_file() for d in definitions):
                return f"nuget:{name}/{sub.as_posix()}"
    return None


def _config_text(data):
    if data.startswith((codecs.BOM_UTF32_BE, codecs.BOM_UTF32_LE)):
        return data.decode("utf-32")
    if data.startswith((codecs.BOM_UTF16_BE, codecs.BOM_UTF16_LE)):
        return data.decode("utf-16")
    return data.decode("utf-8-sig")


def _lv6_violations(text, identity):
    return [f"{identity}:{line_no}：禁止在分析器配置文件里覆写 LV6* 规则（{line.strip()}）"
            for line_no, line in enumerate(text.splitlines(), 1) if _LV6_KEY.match(line)]


def _integer_level(raw):
    match = re.fullmatch(r"([+-]?)0*([0-9]{1,10})", raw or "")
    if match:
        level = int(match[1] + match[2])
        if -(2**31) <= level < 2**31:
            return level
    return None


def effective_global_level(identity, value):
    level = _integer_level(value)
    if level is not None:
        return level
    return 100 if Path(identity).name.lower() == ".globalconfig" else 0


def _known_option(key):
    return key == "generated_code" or _SEVERITY.fullmatch(key)


def _ordered_options(options):
    # 同段内独立严重级别与 generated_code 可以换序，稳定排序保留重复键。
    result, known = [], []
    for key, value in options:
        if _known_option(key):
            known.append([key, value])
        else:
            result.extend(sorted(known, key=lambda item: item[0]))
            known.clear()
            result.append([key, value])
    result.extend(sorted(known, key=lambda item: item[0]))
    return result


def config_admission_key(config):
    if config is None or "sections" not in config:
        return config  # 旧版登记保留原身份；新字段须首次审核。
    header = config["global_config"]
    level = header["effective_level"] if header else None
    return [PROJECTION_VERSION, config["root"], level, config["sections"], config["opaque_sha256"], sorted(config["projects"])]


def config_projection_hash(record):
    projection = json.dumps(config_admission_key(record), ensure_ascii=False, separators=(",", ":"))
    return sha256_text(projection)


def _require_object(value, what: str) -> dict:
    if not isinstance(value, dict):
        raise GateError(f"{what}应为对象。")
    return value


def _require_list(value, what: str) -> list:
    if not isinstance(value, list):
        raise GateError(f"{what}应为数组。")
    return value


def _require_string(value, what: str) -> str:
    if not isinstance(value, str):
        raise GateError(f"{what}应为字符串。")
    return value


def _require_int(value, what: str) -> int:
    if isinstance(value, bool) or not isinstance(value, int):
        raise GateError(f"{what}应为整数。")
    return value


def _require_bool(value, what: str) -> bool:
    if not isinstance(value, bool):
        raise GateError(f"{what}应为布尔值。")
    return value


def _require_string_list(value, what: str) -> list:
    for index, item in enumerate(_require_list(value, what)):
        _require_string(item, f"{what}的第 {index + 1} 项")
    return value


def validate_configuration_projection(configs, policy, what="编译配置", *, legacy_hash=None):
    """两方的当前登记共用 v1 校验。仅旧边界基线适配器提供历史摘要函数。"""
    _require_object(configs, what + ".analyzer_configs")
    _require_object(policy, what + ".diagnostic_policy")
    names = set(PROJECT_NAMES) | {TOOL_NAME}
    bindings = defaultdict(set)
    seen = []
    for project, row in policy.items():
        name, slash, tfm = project.partition("/")
        if name not in names or not slash or not tfm or "/" in tfm:
            raise GateError(f"{what}.diagnostic_policy 的工程/TFM 无效：{project}")
        seen.append(name)
        label = f"{what}.diagnostic_policy.{project}"
        _require_object(row, label)
        props = _require_object(row.get("properties"), label + ".properties")
        if legacy_hash is not None:
            _require_string_list(row.get("arguments"), label + ".arguments")
            for key in CONFIG_PROPERTIES:
                _require_string(props.get(key), label + "." + key)
        else:
            if tfm != (TOOL_TFM if name == TOOL_NAME else "net10.0"):
                raise GateError(f"{label} 的目标框架不符。")
            if _require_int(row.get("projection"), label) != PROJECTION_VERSION:
                raise GateError(f"{label} 投影版本不符。")
            validate_warning_options(row.get("arguments"), label)
            _require_string_list(props.get("assemblies"), label + ".assemblies")
            _require_string_list(props.get("modes"), label + ".modes")
            for key, pair in _require_object(props.get("opaque"), label + ".opaque").items():
                if (key not in CONFIG_PROPERTIES or len(_require_string_list(pair, label)) != 2
                        or hashlib.sha256(pair[0].encode()).hexdigest() != pair[1]):
                    raise GateError(f"{label} 未知属性原值与摘要不符。")
        for ref in _require_string_list(row.get("configs"), label + ".configs"):
            if ref in ("generated:msbuild", "generated:audit"):
                continue
            if ref not in configs:
                raise GateError(f"{label} 引用了未登记的配置 {ref}。")
            bindings[ref].add(name)
    if sorted(seen) != sorted(names):
        raise GateError(f"{what}.diagnostic_policy 须登记六工程各自的 TFM。")
    for path, record in configs.items():
        label = f"{what}.analyzer_configs.{path}"
        _require_object(record, label)
        for key in ("global_config", "opaque_sha256"):
            if key not in record:
                raise GateError(f"{label} 缺少 {key}。")
        _require_string(record.get("root"), label + ".root")
        projects = _require_string_list(record.get("projects"), label + ".projects")
        if not projects or sorted(projects) != sorted(bindings[path]):
            raise GateError(f"{label}.projects 与工程配置引用不一致。")
        header = record["global_config"]
        if header is not None:
            _require_object(header, label + ".global_config")
            for key in ("is_global", "global_level"):
                if key not in header or (header[key] is not None and not isinstance(header[key], str)):
                    raise GateError(f"{label}.global_config 的 {key} 缺失或类型不符。")
            level = _require_int(header.get("effective_level"), label + ".effective_level")
            if level != effective_global_level(path, header["global_level"]):
                raise GateError(f"{label}.effective_level 与原始配置头不符。")
        for section in _require_list(record.get("sections"), label + ".sections"):
            _require_object(section, label + ".section")
            _require_string(section.get("section"), label + ".section")
            for pair in _require_list(section.get("options"), label + ".options"):
                if len(_require_string_list(pair, label + ".options")) != 2:
                    raise GateError(f"{label}.options 需要选项名、值。")
        if record["opaque_sha256"] is not None:
            require_sha256(record["opaque_sha256"], label + ".opaque_sha256")
            if legacy_hash is None:
                raw = _require_string(record.get("opaque_bytes"), label)
                if not re.fullmatch(r"(?:[a-f0-9]{2})*", raw) or hashlib.sha256(bytes.fromhex(raw)).hexdigest() != record["opaque_sha256"]:
                    raise GateError(f"{label} 原始配置摘要不符。")
        digest = legacy_hash(record) if legacy_hash is not None else config_projection_hash(record)
        if require_sha256(record.get("sha256"), label) != digest:
            raise GateError(f"{label} 的规范配置摘要与登记不符。")


def analyzer_config_state(identity, data, digest):
    """只规范化裁定允许折叠的语法。无法证明语义等价时，原字节摘要进入准入键。"""
    opaque = data.startswith(codecs.BOM_UTF32_BE)
    try:
        text = _config_text(data)
    except UnicodeError:
        text = data.decode("utf-8", errors="replace")
        opaque = True
    sections = []
    section, options, header = "", [], {}
    if re.search(r"[\x00-\x08\x0b\x0c\x0e-\x1f]", text):
        opaque = True
    for raw in re.split(r"\r\n?|[\n\x85\u2028\u2029]", text):
        if any(c.isspace() and c not in " \t\xa0" for c in raw) or "\ufeff" in raw:
            opaque = True
        line = raw.strip(" \t\xa0")
        if not line or line.startswith(("#", ";")):
            continue
        if "\\" in re.split(r"[#;]", line, maxsplit=1)[0]:
            opaque = True
        if line.startswith("["):
            if options:
                sections.append({"section": section, "options": _ordered_options(options)})
            scope = re.fullmatch(r"(\[[^#;]+\])\s*(?:[#;].*)?", line)
            section, options = (scope[1] if scope else line), []
            if not scope:
                opaque = True
            continue
        match = re.fullmatch(r"([\w.Δδ\-]+)[ \t\xa0]*[:=][ \t\xa0]*(.*)", line, flags=re.ASCII)
        if not match:
            opaque = True
            continue
        key = match[1].lower()
        value = re.split(r"[#;]", match[2], maxsplit=1)[0].strip()
        if not section and key in ("root", "is_global", "global_level"):
            if key in header:
                opaque = True
            header[key] = value
        elif key not in _FORMAT_KEYS:
            lower = value.lower()
            if key == "generated_code" or _SEVERITY.fullmatch(key):
                choices = ("true", "false") if key == "generated_code" else (
                    "default", "error", "warning", "suggestion", "silent", "none")
                if lower in choices and value.isascii():
                    value = lower
                else:
                    opaque = True
            elif lower == "unset" and value.isascii():
                value = lower
            options.append((key, value))
    if options:
        sections.append({"section": section, "options": _ordered_options(options)})
    global_config = None
    if "is_global" in header or Path(identity).name.lower() == ".globalconfig":
        raw_level = header.get("global_level")
        global_config = {"is_global": header.get("is_global"), "global_level": raw_level,
                         "effective_level": effective_global_level(identity, raw_level)}
        if raw_level is not None and _integer_level(raw_level) is None:
            opaque = True
    elif "global_level" in header:
        opaque = True
    root = header.get("root", "false").lower()
    if root not in ("true", "false"):
        opaque = True
    record = {"root": "" if root == "false" else root, "global_config": global_config, "projects": [],
              "sections": sections, "opaque_sha256": digest if opaque else None}
    if opaque:
        record["opaque_bytes"] = data.hex()
    return record, _lv6_violations(text, identity)


def _sdk_generated_shape(data):
    try:
        lines = [line.strip() for line in _config_text(data).splitlines() if line.strip()]
    except UnicodeError:
        return False
    if not lines or lines[0] != "is_global = true":
        return False
    in_section = False
    for line in lines[1:]:
        if re.fullmatch(r"\[.+\]", line):
            in_section = True
            continue
        template = r"build_metadata\.[\w.-]+\.[\w.-]+" if in_section else r"build_property\.[\w.-]+"
        if not re.fullmatch(template + r"\s*=.*", line):
            return False
    return True


def _audit_generated_shape(repo, receipt, data):
    expected = ["is_global = true", f"build_property.Lv6AuditNonce = {receipt['nonce']}",
                f"build_property.Lv6AuditProject = {receipt['project']['name']}"]
    for key, field in (("Lv6AuditFactRoot", "fact_root"), ("Lv6AuditPresentationRoot", "presentation_root")):
        value = str(repo / receipt[field]) + os.sep
        expected.append(f"build_property.{key} = {value}")
    try:
        return _config_text(data).splitlines() == expected
    except UnicodeError:
        return False


@dataclass(frozen=True)
class ConfigInput:
    raw: str
    lexical: str
    role: str
    identity: str
    definitions: tuple[str, ...]
    sha256: str


@dataclass
class CompilerConfiguration:
    configs: dict
    diagnostic_policy: dict
    inputs: dict
    violations: list
    commands: dict
    assets: dict

    def differences(self, prior_configs, prior_policy):
        """返回 (定位, 说明)。两张表可来自调用者自己的基线；差异都需要决策。"""
        changes = []
        for identity in sorted(prior_configs.keys() | self.configs.keys()):
            old, new = prior_configs.get(identity), self.configs.get(identity)
            if config_admission_key(old) != config_admission_key(new):
                detail = ""
                if old and new and old.get("global_config") and new.get("global_config"):
                    previous = old["global_config"].get("effective_level")
                    level = new["global_config"]["effective_level"]
                    if previous != level:
                        detail = f"（global_level {previous} → {level}）"
                changes.append((identity, f"{identity} 的规范配置或生效工程有变化{detail}"))
        for project in sorted(prior_policy.keys() | self.diagnostic_policy.keys()):
            old, new = prior_policy.get(project, {}), self.diagnostic_policy.get(project, {})
            for key in sorted(old.keys() | new.keys()):
                if old.get(key) != new.get(key):
                    changes.append((project, f"{project} 的诊断策略 {key} 有变化：{old.get(key)} → {new.get(key)}"))
        return changes


def _config_items(repo, entries):
    items = defaultdict(list)
    for entry in entries:
        if entry.get("path") and entry.get("defining_project"):
            items[repo / entry["path"]].append(repo / entry["defining_project"])
    return items


_SDK_DIR = "Sdks/Microsoft.NET.Sdk"
_STYLE = _SDK_DIR + "/codestyle/cs"
SDK_ANALYZERS = {
    f"{_SDK_DIR}/{folder}/Microsoft.CodeAnalysis.{language}{family}{suffix}.dll"
    for folder, family, suffixes in (("analyzers", "NetAnalyzers", ("",)),
                                     ("codestyle/cs", "CodeStyle", ("", ".Fixes")))
    for language in ("", "CSharp.") for suffix in suffixes
}


def sdk_selection(repo, receipt, parsed, context, inputs, violations):
    project, props = receipt["project"], receipt["properties"]
    name, root = project["name"], Path(project["sdk_root"])
    actual = {repo / path for path in parsed["analyzers"]}
    definitions = _config_items(repo, receipt["items"]["Analyzer"])
    target = root / _SDK_DIR / "targets/Microsoft.NET.ConflictResolution.targets"
    assemblies = []
    for relative in sorted(SDK_ANALYZERS):
        path = root / relative
        if path in actual:
            if (not _exact_file(path, root, relative) or not path.is_file() or definitions.get(path) != [target]
                    or not _exact_file(target, root, target.relative_to(root))):
                violations.append(f"{name}：SDK 分析器来源未经核验 {path}")
            assemblies.append(relative)
    modes = [match[1] for entry in inputs if entry.role == "sdk"
             and (match := re.fullmatch(r"analysislevel_[0-9.]+_([a-z]+)(?:_warnaserror)?[.]globalconfig",
                                       Path(entry.identity).name))]
    if context.recommended(name) and (modes != ["recommended"] or set(assemblies) != SDK_ANALYZERS):
        violations.append(f"{name}：Recommended 须实际挂载 Recommended 配置与 SDK CodeStyle 分析器。")
    selection = {"assemblies": assemblies, "modes": modes, "opaque": {}}
    mode = r"(?:default|none|minimum|recommended|all|allenabledbydefault|alldisabledbydefault)"
    for key, pattern in (("AnalysisMode", mode), ("EnforceCodeStyleInBuild", r"true|false|on|off|yes|no"),
                         ("AnalysisLevel", rf"(?:none|latest|preview|[1-9][0-9]*(?:[.]0){{0,2}})(?:-{mode})?")):
        raw = props[key]
        if raw and not re.fullmatch(pattern, raw, re.I | re.ASCII):
            selection["opaque"][key] = [raw, sha256_text(raw)]
    return selection


def validate_layout(repo, receipt, context):
    p, props = receipt["project"], receipt["properties"]
    name = p["name"]
    framework = TOOL_TFM if name == TOOL_NAME else "net10.0"
    platform = "AnyCPU" if name == TOOL_NAME else "x64"
    if (props["AuditMode"] != context.mode or p["configuration"] != context.configuration
            or props["Configuration"] != context.configuration or p["target_framework"] != framework
            or props["Platform"] != platform or props["PlatformName"] != platform or p["platform"] != platform
            or Path(receipt["snapshot"]["project"]) != repo / p["path"]):
        raise GateError(f"{name} 的工程、模式、Configuration、平台或 TFM 与启动语境不符。")
    base = context.base(repo, name)
    directory = repo / p["directory"]
    root = Path(context.artifacts) if context.artifacts else repo
    artifacts = bool(context.artifacts)
    assets = base / "project.assets.json"
    if (directory / props["BaseIntermediateOutputPath"] != base or Path(props["MSBuildProjectExtensionsPath"]) != base
            or Path(props["ProjectAssetsFile"]) != assets or not _exact_file(assets, root, assets.relative_to(root))
            or not assets.is_file() or props["RuntimeIdentifier"] or props["ArtifactsPath"] != context.artifacts
            or any((props[k].lower() == "true") != artifacts for k in (
                "UseArtifactsOutput", "UseArtifactsIntermediateOutput", "IncludeProjectNameInArtifactsPaths"))
            or artifacts and (props["ArtifactsProjectName"] != name or props["ArtifactsPivots"] != "release")
            or props["AppendTargetFrameworkToOutputPath"].lower() != "true"
            or props["AppendPlatformToOutputPath"].lower() != str(platform != "AnyCPU").lower()):
        raise GateError(f"{name} 的 SDK 布局或还原资产路径与启动语境不符。")


class _ProjectConfigs:
    """把最终项的定义方与实参逐项配对；只有 SDK 转交全局候选时才追到上游定义。"""

    def __init__(self, repo, audit_dir, receipt, context):
        self.context = context
        project, items = receipt["project"], receipt["items"]
        self.repo, self.audit_dir, self.receipt = repo, audit_dir, receipt
        self.name, self.tfm = project["name"], project["target_framework"]
        self.sdk = Path(project["sdk_root"])
        self.final = _config_items(repo, items["EditorConfigFiles"])
        self.candidates = _config_items(repo, items["GlobalAnalyzerConfigFiles"])
        self.assets = load_assets(repo, receipt, context=context)
        self.core = self.sdk / _MANAGED_TARGET
        project_dir = repo / project["directory"]
        middle = context.middle(repo, self.name)
        self.root = Path(context.artifacts) if context.artifacts else repo
        self.captured = project_dir / receipt["properties"]["IntermediateOutputPath"]
        self.generated = middle / (self.name + ".GeneratedMSBuildEditorConfig.editorconfig")
        self.intermediate = repo / project["intermediate_output_path"]
        self.sdk_output = compiler_config_path(receipt["properties"]["GeneratedMSBuildEditorConfigFile"], project_dir)
        self.audit = None
        if self.name != TOOL_NAME:
            sarif = receipt.get("sarif")
            if not isinstance(sarif, str) or not Path(sarif).is_absolute() or Path(sarif).name != f"{self.name}.{self.tfm}.sarif":
                raise GateError(f"工程 {self.name} 的回执 sarif 路径与工程名或目标框架不符。")
            self.audit = Path(sarif).with_suffix(".globalconfig")

    def classify(self, arg):
        path = Path(arg.lexical)
        final = self.final.get(path)
        if not arg.host_path or not final or arg.host_path.resolve() != path.resolve():
            return None
        defining = final.pop(0)
        definitions = {defining}
        if path == self.audit:
            if (defining == self.repo / AUDIT_TARGETS and _exact_file(defining, self.repo, AUDIT_TARGETS)
                    and _exact_file(self.audit_dir / path.name, self.audit_dir, path.name)
                    and path.resolve() == path.parent.resolve() / path.name):
                return "audit-generated", "generated:audit", self.audit_dir / path.name, definitions
            return None
        if defining == self.repo / AUDIT_TARGETS:
            return None
        if path == self.generated or (arg.lexical == self.sdk_output.lexical and defining == self.core):
            if (path == self.generated and path == Path(self.sdk_output.lexical)
                    and self.intermediate == self.captured == path.parent and defining == self.core
                    and _exact_file(defining, self.sdk, _MANAGED_TARGET)
                    and _exact_file(path, self.root, path.relative_to(self.root))):
                return "msbuild-generated", "generated:msbuild", path, definitions
            return None
        if defining == self.core and not _exact_file(defining, self.sdk, _MANAGED_TARGET):
            return None
        if defining == self.core and self.candidates.get(path):
            definitions = {self.candidates[path].pop(0)}
        if self.context.artifacts and (path.is_relative_to(self.root) or path.resolve().is_relative_to(self.root)):
            return None
        if path.is_relative_to(self.repo):
            if any(not d.is_file() for d in definitions):
                return None
            physical = path.resolve()
            if not physical.is_relative_to(self.repo):
                return None
            if any(_OUTPUT_PARTS.intersection(p.relative_to(self.repo).parts) for p in (path, physical)):
                return None
            identity = path.relative_to(self.repo).as_posix()
            if identity.startswith(("sdk:", "nuget:", "generated:", "repo:")):
                identity = "repo:" + identity
            return "repository", identity, path, definitions
        for folder, target in ((_NET_ANALYZERS, "Microsoft.CodeAnalysis.NetAnalyzers.targets"),
                                (_STYLE + "/build", "Microsoft.CodeAnalysis.CSharp.CodeStyle.targets")):
            sdk_target = self.sdk / folder / target
            if (path.parent == self.sdk / folder / "config" and definitions == {sdk_target}
                    and _exact_file(sdk_target, self.sdk, sdk_target.relative_to(self.sdk)) and sdk_target.is_file()
                    and _exact_file(path, self.sdk, path.relative_to(self.sdk))):
                return "sdk", "sdk:" + path.relative_to(self.sdk).as_posix(), path, definitions
        identity = package_config_identity(path, definitions, self.assets, self.tfm)
        return ("nuget", identity, path, definitions) if identity else None


def _config_order(inputs, configs):
    # 只在连续的已知全局输入之间交换不同优先级。普通配置、陌生载体是顺序边界。
    ordered, globals_ = [], []
    for entry in inputs:
        record = configs.get(entry.identity)
        if record is None:  # 两种已核实模板均含 is_global 且没有 global_level
            globals_.append((0, entry.identity))
        elif record["global_config"] and not record["opaque_sha256"]:
            globals_.append((record["global_config"]["effective_level"], entry.identity))
        else:
            ordered.extend(ref for _, ref in sorted(globals_, key=lambda pair: pair[0]))
            globals_.clear()
            ordered.append(entry.identity)
    ordered.extend(ref for _, ref in sorted(globals_, key=lambda pair: pair[0]))
    return ordered


def _preventive_lv6(repo, active):
    violations = []
    for root, dirs, files in os.walk(repo):
        dirs[:] = [d for d in dirs if d not in _OUTPUT_PARTS]
        for name in files:
            if not name.lower().endswith((".editorconfig", ".globalconfig")):
                continue
            path = Path(root) / name
            identity = path.relative_to(repo).as_posix()
            if identity in active or not path.is_file() or not path.resolve().is_relative_to(repo):
                continue
            data = path.read_bytes()
            try:
                text = _config_text(data)
            except UnicodeError:
                text = data.decode("utf-8", errors="replace")
            violations.extend(_lv6_violations(text, identity))
    return violations


def observe_compiler_configuration(repo: Path, audit_dir: Path, receipts: dict, *, context: BuildContext) -> CompilerConfiguration:
    """消费 load_receipts 验证过的同轮六工程。证据错误抛 GateError(2)，硬规则在 violations。"""
    repo, audit_dir = repo.resolve(), audit_dir.resolve()
    if not isinstance(context, BuildContext) or receipts.keys() != set(PROJECT_NAMES) | {TOOL_NAME}:
        raise GateError("配置准入需要同轮六个工程的回执。")
    if any(r.get("version") != RECEIPT_VERSION for r in receipts.values()) or len({r["nonce"] for r in receipts.values()}) != 1:
        raise GateError("配置准入需要同一轮的 v6 回执。")
    if len({(r["project"]["sdk_root"], r["compiler"]["version"]) for r in receipts.values()}) != 1:
        raise GateError("六工程的 SDK 或编译器构建身份不一致。")
    return observe_project_configurations(repo, audit_dir, receipts, context=context)


def observe_project_configurations(repo, audit_dir, receipts, *, context):
    """逐工程验证已认证回执，专项测试也可独立验证工具与单个工程。"""
    configs, policies, inputs, commands = {}, {}, {}, {}
    violations = []
    files, assets = {}, {}
    for name, receipt in receipts.items():
        validate_layout(repo, receipt, context)
        origin_table = _ProjectConfigs(repo, audit_dir, receipt, context)
        assets[name] = origin_table.assets
        parsed = commands[name] = _parse_csc_args(repo, receipt, context)
        final = receipt["items"]["EditorConfigFiles"]
        seals = receipt["csc_config_inputs"]
        if [e["path"] for e in final] != [os.path.normpath(e["path"]) for e in seals]:
            violations.append(f"{name}：配置来源快照与实际 Csc 顺序或重数不符。")
        elif any(e["sha256"] != seal["sha256"] for e, seal in zip(final, seals)):
            raise GateError(f"{name}：配置快照与实参摘要不符。")
        violations.extend(parsed["violations"])
        loaded = inputs[name] = []
        source_error = False
        for arg, seal in zip(parsed["analyzer_configs"], receipt["csc_config_inputs"], strict=True):
            origin = origin_table.classify(arg)
            if arg.host_path is not None and os.path.normpath(seal["path"]) != arg.lexical:
                raise GateError(f"{name}：配置摘要路径与 Csc 实参不符：{arg.raw}")
            if origin is None and arg.host_path is None:
                violations.append(f"{name}：配置来源未经核验，Csc 实参 {arg.raw!r}（{arg.lexical}）")
                source_error = True
                continue
            file = origin[2] if origin else Path(arg.lexical)
            if file == origin_table.audit:
                file = audit_dir / file.name
            if file not in files:
                try:
                    data = file.read_bytes()
                except OSError as error:
                    raise GateError(f"{name}：无法读取本轮配置 {file}：{error}") from error
                files[file] = data, hashlib.sha256(data).hexdigest()
            data, digest = files[file]
            if digest != seal["sha256"]:
                raise GateError(f"{name}：配置 {file} 的原文件字节与本轮回执摘要不符。")
            if origin is None:
                violations.append(f"{name}：配置来源未经核验，Csc 实参 {arg.raw!r}（{arg.lexical}）")
                source_error = True
                continue
            role, identity, _, definitions = origin
            loaded.append(ConfigInput(arg.raw, arg.lexical, role, identity, tuple(str(d) for d in sorted(definitions)), digest))
            if role == "msbuild-generated":
                if not _sdk_generated_shape(data):
                    violations.append(f"{name}：配置来源 {file} 不符合 SDK 生成模板")
            elif role == "audit-generated":
                if not _audit_generated_shape(repo, receipt, data):
                    violations.append(f"{name}：配置来源 {file} 不符合本轮审计配置的固定键与令牌")
            else:
                record, errors = analyzer_config_state(identity, data, digest)
                violations.extend(f"{name}：{error}" for error in errors)
                if identity in configs and config_admission_key(dict(configs[identity], projects=[])) != config_admission_key(record):
                    raise GateError(f"同一配置身份 {identity} 在各工程的内容不一致。")
                stored = configs.setdefault(identity, record)
                if name not in stored["projects"]:
                    stored["projects"].append(name)
        if not source_error and not any(entry.role == "msbuild-generated" for entry in loaded):
            violations.append(f"{name}：缺少 SDK 生成配置绑定。")
        if origin_table.audit and not any(entry.role == "audit-generated" for entry in loaded) and not source_error:
            raise GateError(f"{name}：缺少本轮审计生成配置实参 {origin_table.audit.name}")
        policies[f"{name}/{origin_table.tfm}"] = {
            "projection": PROJECTION_VERSION,
            "arguments": parsed["warnings"],
            "properties": sdk_selection(repo, receipt, parsed, context, loaded, violations),
            "configs": _config_order(loaded, configs),
        }
    for record in configs.values():
        record["projects"].sort()
        record["sha256"] = config_projection_hash(record)
    violations.extend(_preventive_lv6(repo, configs))
    return CompilerConfiguration(dict(sorted(configs.items())), dict(sorted(policies.items())), inputs, violations, commands, assets)
