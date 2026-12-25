#!/usr/bin/env python3
"""架构边界、诊断基线与空白格式门禁的封闭矩阵（D129、D130）。各步骤核对退出码、输出与实际证据。

每个用例在一份只含源文件的独立仓库副本里执行（artifacts/static-gate-matrix/<run>/<用例>/repo/）：
副本取 git ls-files -co --exclude-standard 的内容并在副本内 git init 提交一次，按步骤执行真实构建或对同一份证据离线复核。
通过后删除副本并保留每步日志，失败保留副本并打印路径（--keep 全部保留）。a01 是交付程序本身，在真实工作区串行执行
（3 轮 --fast + 1 轮 --verify-package）；其余用例按 --jobs 并行。C 组（空白格式门禁）的用例不需要还原，
直接运行 tools/check_format.py（脚本把工作区内容复制到临时目录里校验，副本里有什么就校验什么）；C53 用合成输出
验证覆盖核对与逐条诊断识别，C54 核对只在 Release x64 参与编译的源文件同样受检，C55 用假的 dotnet 核对格式化器
异常退出时不下格式结论，C56 核对校验不改写工作区。

用法：python3 tools/test_static_gates.py [--jobs N] [--only a02,a05] [--keep] [--list] [--skip-real]
退出码：0 全部符合预期；1 有用例不符；2 矩阵自身出错。
"""
from __future__ import annotations

import argparse
import copy
import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
import textwrap
import threading
import time
from concurrent.futures import ThreadPoolExecutor, as_completed
from dataclasses import dataclass, field
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
WORK_PARENT = ROOT / "artifacts" / "static-gate-matrix"
GATE = "tools/check_boundaries.py"
CHECK = "build/check.sh"
BASELINE = "build/boundary-baseline.json"
GATE_OK = "结果：通过"
GATE_WRITTEN = "结果：基线已写入"
GATE_REFUSED = "结果：拒绝写入基线"
GATE_FAILED = "结果：未通过"
CHECK_OK = "门禁通过，共"
STEP_TIMEOUT = 1800
ANSI = re.compile(r"\x1b\[[0-9;]*[A-Za-z]")
PRINT_LOCK = threading.Lock()

TIFF_CSPROJ = "src/Lv6.Remark.Tiff/Lv6.Remark.Tiff.csproj"
MAIN_CSPROJ = "src/Lv6.Remark/Lv6.Remark.csproj"
TOOL_CSPROJ = "tools/Lv6.Remark.StaticAudit/Lv6.Remark.StaticAudit.csproj"
PROPS = "Directory.Build.props"
EDITOR_CORE = "src/Lv6.Remark/Core/Editor/EditorCore.cs"
SKIA_COMPAT = "src/Lv6.Remark/Helpers/SkiaCompat.cs"
EXTRA_CSPROJ = "src/Lv6.Remark.Extra/Lv6.Remark.Extra.csproj"
EDITOR_CORE_ROW = (
    "| 2 | `src/Lv6.Remark/Core/Editor/EditorCore.cs` | `Lv6.Remark.Hosting` | `using` | "
    "只有文件级 `using Lv6.Remark.Hosting;`，文件内未检出对 `Hosting` 类型的直接使用，删除前需以构建验证 |"
)
EDITOR_CORE_BODY = "public class EditorCore : IDisposable\n{\n"
EDITOR_CORE_PROBE = "    private static readonly System.Type ReviewProbe = typeof(Lv6.Remark.Hosting.ImageEditorOptions);\n\n"
IMAGE_OPTIONS = "T:Lv6.Remark.Hosting.ImageEditorOptions"
A11_SYMBOLS = {
    "M:Lv6.Remark.Hosting.ReviewAwaitable.GetAwaiter",
    "M:Lv6.Remark.Hosting.ReviewAwaiter.GetResult",
    "M:Lv6.Remark.Hosting.ReviewHostingExtensions.Add(System.Collections.Generic.IEnumerable{System.Int32},System.Int32)",
    "M:Lv6.Remark.Hosting.ReviewHostingExtensions.Where(System.Collections.Generic.IEnumerable{System.Int32},System.Int32)",
    "M:Lv6.Remark.Hosting.ReviewPoint.#ctor",
    "M:Lv6.Remark.Hosting.ReviewPoint.Deconstruct(System.Int32@,System.Int32@)",
    "T:Lv6.Remark.Hosting.ReviewAwaitable",
    "T:Lv6.Remark.Hosting.ReviewAwaiter",
    "T:Lv6.Remark.Hosting.ReviewHostingExtensions",
    "T:Lv6.Remark.Hosting.ReviewPoint",
}


class MatrixError(Exception):
    """矩阵自身或夹具出错（不是被测门禁的结论）。"""


@dataclass
class Edit:
    """把 rel 里恰好出现一次的 old 换成 new。"""

    rel: str
    old: str
    new: str


@dataclass
class Put:
    """写入 rel：text 是字符串，或 callable(旧文本或 None) -> 字符串。"""

    rel: str
    text: object


@dataclass
class Delete:
    rel: str


@dataclass
class Move:
    src: str
    dst: str


@dataclass
class Restore:
    """从真实仓库拷回原文件。"""

    rel: str


@dataclass
class Command:
    """在副本里执行命令，退出码必须等于 expect。"""

    args: list
    expect: int = 0


@dataclass
class Step:
    label: str
    expect: int
    changes: list = field(default_factory=list)
    argv: list = field(default_factory=list)
    script: str = GATE
    env: dict = field(default_factory=dict)
    must: list = field(default_factory=list)
    must_not: list = field(default_factory=list)
    verify: object = None  # callable(work: Path, output: str) -> list[str]


@dataclass
class Case:
    name: str
    title: str
    steps: list
    real_workspace: bool = False


# ---------------------------------------------------------------- 夹具片段


def item_group(item: str) -> str:
    return "\n  <ItemGroup>\n    " + item + "\n  </ItemGroup>\n</Project>"


def skia_dll() -> str:
    """本机 NuGet 缓存里的 SkiaSharp.dll（A5 的显式 <Reference> 夹具）。"""
    cache = Path(os.environ.get("NUGET_PACKAGES") or Path.home() / ".nuget" / "packages")
    candidates = sorted((cache / "skiasharp").glob("*/lib/net6.0/SkiaSharp.dll"))
    if not candidates:
        raise MatrixError(f"NuGet 缓存里找不到 skiasharp/*/lib/net6.0/SkiaSharp.dll（{cache}）")
    return str(candidates[-1])


def write(argv: list, must: list, verify=None, label="写基线") -> Step:
    return Step(label, 0, [], argv, must=[GATE_WRITTEN, *must], verify=verify)


def editor_core_fixture(*, legacy_baseline=False) -> list:
    """D159 已删除此例外。只在隔离副本还原旧的 using、登记和基线，继续验证例外增减。"""
    header = "| # | 位置 | 反向引用 | 允许符号 | 现状 |\n|---|---|---|---|---|"

    def with_exception(text):
        data = json.loads(text)
        entries = data["reverse_dependencies"]
        if any(entry["file"] == EDITOR_CORE for entry in entries):
            raise ValueError("EditorCore 已有反向引用，需重新核对隔离夹具")
        legacy = json.loads((ROOT / "tools/fixtures/boundary-v7.json").read_bytes())
        entry, = [item for item in legacy["reverse_dependencies"] if item["file"] == EDITOR_CORE]
        entries.append(entry)
        return json.dumps(data, ensure_ascii=False, indent=2) + "\n"

    return [
        Put(EDITOR_CORE, lambda text: "using Lv6.Remark.Hosting;\n" + text),
        Edit("ARCHITECTURE.md", header, header + "\n" + EDITOR_CORE_ROW),
    ] + ([] if legacy_baseline else [Put(BASELINE, with_exception)])


def append_editor_core_probe() -> Edit:
    return Edit(EDITOR_CORE, EDITOR_CORE_BODY, EDITOR_CORE_BODY + EDITOR_CORE_PROBE)


def baseline_of(work: Path) -> dict:
    return json.loads((work / BASELINE).read_text(encoding="utf-8"))


def targets_of(work: Path, file: str) -> dict:
    """基线里某个文件的反向引用：{命名空间: (是否有 using, 符号集合)}。"""
    for entry in baseline_of(work)["reverse_dependencies"]:
        if entry["file"] == file:
            return {target["target"]: (bool(target["using"]), set(target["symbols"])) for target in entry["targets"]}
    return {}


def symbols_of(work: Path, file: str) -> set:
    return {symbol for _, symbols in targets_of(work, file).values() for symbol in symbols}


def expect_equal(actual, expected, what: str) -> list:
    return [] if actual == expected else [f"{what}应为 {sorted(expected) if isinstance(expected, set) else expected}，实际 {sorted(actual) if isinstance(actual, set) else actual}"]


def count_at_least(output: str, text: str, at_least: int) -> list:
    return [] if output.count(text) >= at_least else [f"输出里 {text!r} 出现 {output.count(text)} 次，应至少 {at_least} 次"]


def broken_baseline(old: str, mutate) -> str:
    """把上一步写出的基线文本按 mutate(data) 改坏后重新落盘。"""
    data = json.loads(old)
    mutate(data)
    return json.dumps(data, ensure_ascii=False, indent=2) + "\n"


def missing_policy_control(work, _):
    from check_boundaries import GateError, validate_baseline
    data = baseline_of(ROOT)
    del data["diagnostic_policy"]
    try:
        validate_baseline(data)
    except GateError as error:
        return expect_equal(error.exit_code, 2, "缺少 diagnostic_policy") + expect_equal("diagnostic_policy" in str(error), True, "缺字段定位")
    return ["缺少 diagnostic_policy 仍通过 Schema 核验"]


def drop_reference_key(data: dict) -> None:
    project = data["projects"]["src/Lv6.Remark/Lv6.Remark.csproj"]
    project["references"] = [{"include": "SkiaSharp"}]


def implicit_binding_steps() -> list[Step]:
    core = "src/Lv6.Remark/Core/ReviewEnumerable.cs"
    hosting = "src/Lv6.Remark/Hosting/ReviewBindings.cs"
    return [
        Step("真实查询子句与扩展枚举器", 1, [
            Put(core, "namespace Lv6.Remark.Core; internal sealed class ReviewEnumerable {}"),
            Put(hosting, """namespace Lv6.Remark.Hosting;
internal static class ReviewBindings {
    public static Queue<int> Where(this Queue<int> source, Func<int, bool> predicate) => source;
    public static ReviewEnumerator GetEnumerator(this Lv6.Remark.Core.ReviewEnumerable source) => new();
}
internal struct ReviewEnumerator { public int Current => 0; public bool MoveNext() => false; }
"""),
            Edit(EDITOR_CORE, EDITOR_CORE_BODY, EDITOR_CORE_BODY + """
    private static void ReviewTrueQueryAndLoop() {
        _ = from value in new Queue<int>() where value > 0 select value;
        foreach (var value in new ReviewEnumerable()) { _ = value; }
    }
"""),
        ], must=["M:Lv6.Remark.Hosting.ReviewBindings." + method for method in
                 ("Where(System.Collections.Generic.Queue{System.Int32},System.Func{System.Int32,System.Boolean})",
                  "GetEnumerator(Lv6.Remark.Core.ReviewEnumerable)")] +
                ["M:Lv6.Remark.Hosting.ReviewEnumerator.MoveNext", "P:Lv6.Remark.Hosting.ReviewEnumerator.Current"]),
        Step("Core 集合表达式隐式调用 Hosting 构造器", 1, [
            Restore(EDITOR_CORE), Restore(BASELINE), Restore("ARCHITECTURE.md"),
            Delete("src/Lv6.Remark/Hosting/ReviewHostingExtensions.cs"),
            Put(core, "namespace Lv6.Remark.Core; internal static class Consumer { internal static ReviewCollection Read() => [1, 2]; }"),
            Put(hosting, """namespace Lv6.Remark.Hosting;
internal static class ReviewBuilder {
    public static Lv6.Remark.Core.ReviewCollection Create(ReadOnlySpan<int> values) => new();
}"""),
            Put("src/Lv6.Remark/Presentation/ReviewCollection.cs", """namespace Lv6.Remark.Core;
[System.Runtime.CompilerServices.CollectionBuilder(typeof(Lv6.Remark.Hosting.ReviewBuilder), "Create")]
internal sealed class ReviewCollection : IEnumerable<int> {
    public IEnumerator<int> GetEnumerator() => Enumerable.Empty<int>().GetEnumerator();
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}"""),
        ], must=["M:Lv6.Remark.Hosting.ReviewBuilder.Create(System.ReadOnlySpan{System.Int32})", "0 Error(s)"]),
    ]


ATTRIBUTE_PROBE = "src/Lv6.Remark/Core/ReviewSuppression.cs"
APPROVED_WRITE = ["--write-baseline", "--force", "--note", "D129: 矩阵验证抑制准入"]


def suppression_attribute_steps() -> list[Step]:
    def attribute(name, args):
        return Put(ATTRIBUTE_PROBE, f"[assembly: System.Diagnostics.CodeAnalysis.{name}({args}, Scope = \"module\")]\n")

    return [
        Step("命名实参换序抑制 LV6", 1, [Restore(".editorconfig"),
             attribute("SuppressMessage", 'checkId: "LV6B001", category: "Architecture"')], must=["禁止源码级抑制 suppressmessage LV6B001"]),
        Step("位置与命名实参混用", 1, [attribute("SuppressMessage", '"Architecture", checkId: "LV6B001"')],
             must=["禁止源码级抑制 suppressmessage LV6B001"]),
        Step("UnconditionalSuppressMessage", 1, [attribute("UnconditionalSuppressMessage", '"Architecture", "LV6B001"')],
             APPROVED_WRITE, must=["禁止源码级抑制", "LV6B001", GATE_REFUSED]),
        Step("类别以 LV6 开头、实际抑制 CA1305", 0,
             [attribute("SuppressMessage", 'checkId: "CA1305", category: "LV6 related code"')],
             APPROVED_WRITE, must=[GATE_WRITTEN], must_not=["禁止源码级抑制"]),
        Step("已登记 CA1305 以位置实参复核", 0, [attribute("SuppressMessage", '"LV6 related code", "CA1305"')], must=[GATE_OK]),
    ]


def evidence_integrity_steps() -> list[Step]:
    source = "src/Lv6.Remark/Core/ReviewEvidence.cs"
    bundle = "artifacts/evidence"
    audit = bundle + "/audit"
    sarif = audit + "/Lv6.Remark.net10.0.sarif"
    receipt = audit + "/Lv6.Remark.net10.0.receipt.json"
    offline = ["--audit-dir", audit]
    rebuilt = "artifacts/evidence-rebuilt"
    sealed_pairs = [f"{project}.net10.0.{suffix}" for project in ("Lv6.Remark", "Lv6.Remark.Tiff")
                    for suffix in ("sarif", "receipt.json")]

    def check_receipt(work, _):
        from static_gate_common import GateError, validate_receipt
        path = work / receipt
        original = json.loads(path.read_bytes())
        errors = expect_equal(original["version"], 6, "回执版本")
        for field in ("version", "csc_config_inputs", "sha256", "snapshot", "warning_options", "compiler", "nonce", "tfm", "project"):
            data = json.loads(path.read_bytes())
            if field == "version":
                data["version"] = 4
            elif field in ("nonce", "tfm", "project"):
                data["snapshot"][field] = "wrong"
            elif field == "sha256":
                data["csc_config_inputs"][0][field] = "0" * 64
            else:
                del data[field]
            try:
                validate_receipt(data, path, "Lv6.Remark", original["nonce"])
                errors.append("回执损坏仍获准：" + field)
            except GateError as error:
                errors += expect_equal(error.exit_code, 2, "损坏回执 " + field)
        return errors

    def check_rebuilt(work, output):
        first = work / audit
        second = work / rebuilt / "audit"
        if json.loads((first / "build.json").read_bytes())["nonce"] == json.loads((second / "build.json").read_bytes())["nonce"]:
            return ["两次构建须独立取令牌"]
        return [f"{name} 应由第二次编译重新产出" for name in sealed_pairs
                if (first / name).read_bytes() == (second / name).read_bytes()]

    def edit_fact(old, kind, edit):
        data = json.loads(old)
        results = data["runs"][0]["results"]
        matches = [(row, props) for row in results if
                   (props := row.get("properties", {}).get("customProperties", {})).get("kind") == kind
                   and props.get("path", "").endswith("/" + source)]
        if len(matches) != 1:
            raise MatrixError(f"{source} 的 {kind} 事实应恰好一条，实际 {len(matches)}")
        row, props = matches[0]
        edit(results, row, props)
        return json.dumps(data)

    def changed(kind, edit):
        return [Command(["cp", sarif + ".original", sarif]), Put(sarif, lambda old: edit_fact(old, kind, edit))]

    return [
        Step("真实越界证据对照", 1, [Restore(BASELINE), Delete(ATTRIBUTE_PROBE),
             Put(source, "namespace Lv6.Remark.Core; internal class Probe { internal Type Read() => typeof(Avalonia.Controls.Button); }"),
             Command([sys.executable, GATE, "build", "--results-dir", bundle]),
             Command(["cp", receipt, receipt + ".original"]),
             Command(["cp", sarif, sarif + ".original"])], offline, must=["新增反向引用（T:Avalonia.Controls.Button）"], verify=check_receipt),
        Step("只删这一条越界事实", 1, changed("reference", lambda results, row, props: results.remove(row)), offline,
             must=["事实"], must_not=["新增反向引用"]),
        Step("保持事实数、替换符号", 1, changed("reference", lambda _, row, props: props.update(symbol="T:System.Object", target="System")),
             offline, must=["摘要"], must_not=["新增反向引用"]),
        Step("文件事实缺 sha256", 2, changed("file", lambda _, row, props: props.pop("sha256")), offline, must=["sha256"]),
        Step("文件事实占位哈希", 2, changed("file", lambda _, row, props: props.update(sha256="0" * 64)), offline, must=["sha256"]),
        Step("删除整个文件事实", 2, changed("file", lambda results, row, props: results.remove(row)), offline, must=["file"]),
        Step("Compile 源文件在磁盘消失", 2, [Command(["cp", sarif + ".original", sarif]), Move(source, source + ".bak")],
             offline, must=[source]),
        Step("回执缺少 SARIF 摘要", 2, [Move(source + ".bak", source),
             Put(receipt, lambda old: broken_baseline(old, lambda data: data.pop("sarif_sha256", None)))],
             offline, must=["sarif_sha256"]),
        Step("改写回执里的审计属性", 1, [Command(["cp", receipt + ".original", receipt]),
             Put(receipt, lambda old: broken_baseline(old, lambda data: data["properties"].update(AnalysisMode="None")))],
             offline, must=["回执摘要"], must_not=["新增反向引用"]),
        Step("同份源码再次真实编译并封存，仍检出同一越界", 1, [Command(["cp", receipt + ".original", receipt]),
             Command([sys.executable, GATE, "build", "--results-dir", rebuilt])],
             ["--audit-dir", rebuilt + "/audit"], must=["新增反向引用（T:Avalonia.Controls.Button）"], verify=check_rebuilt),
        Step("两份重新封存的 SARIF 连同配套回执混入首轮", 2,
             [Command(["cp", f"{rebuilt}/audit/{name}", f"{audit}/{name}"]) for name in sealed_pairs],
             offline, must=["令牌"], must_not=["新增反向引用"]),
    ]


def suppression_admission_steps() -> list[Step]:
    force = ["--write-baseline", "--force"]
    config = "src/Lv6.Remark/.globalconfig"
    compile_step, offline = config_evidence("root")
    return [
        Step("root 指令变化", 1, [Restore(BASELINE), Edit(".editorconfig", "root = true", "root = false"), compile_step], offline, must=[".editorconfig", GATE_FAILED]),
        Step("root 变化拒绝普通写入", 1, argv=[*offline, "--write-baseline"], must=[GATE_REFUSED, "--note"]),
        Step("root 变化拒绝仅强制写入", 1, argv=[*offline, *force], must=[GATE_REFUSED, "--note"]),
        Step("root 变化经决策登记", 0, argv=[*offline, *APPROVED_WRITE], must=[GATE_WRITTEN]),
        Step("注释和排版保持规范哈希", 0, [Restore(BASELINE), Restore(".editorconfig"), Put(".editorconfig", lambda old: old + "\n# review\n[*.cs]\nindent_size = 2\n")], must=[GATE_OK]),
        Step("新严重级别缺少决策", 1, [Put(".editorconfig", lambda old: old + "\ndotnet_diagnostic.CA1305.severity = none\n")],
             force, must=["--note", GATE_REFUSED]),
        Step("不存在的决策编号", 1, argv=[*force, "--note", "D99999: 示例"], must=["DECISIONS.md", GATE_REFUSED]),
        Step("有决策的手写配置", 0, argv=APPROVED_WRITE, must=[GATE_WRITTEN]),
        Step("登记后复核", 0, must=[GATE_OK]),
        Step("globalconfig 的 generated_code", 1, [
             Put(ATTRIBUTE_PROBE, "namespace Lv6.Remark.Core; internal class ReviewGenerated {}\n"),
             Command([sys.executable, "-c", """from pathlib import Path
import sys
config, source = map(Path, sys.argv[1:])
config.write_text(f"is_global = true\\n[{source.resolve().as_posix()}]\\ngenerated_code = true\\n", encoding="utf-8")
""", config, ATTRIBUTE_PROBE])], force, must=["--note", GATE_REFUSED]),
        Step("源码 pragma 缺少决策", 1, [Delete(config), Put(ATTRIBUTE_PROBE, "#pragma warning disable CA1305\n")],
             force, must=["--note", GATE_REFUSED]),
        Step("普通写入也须经过准入", 1, argv=["--write-baseline"], must=[GATE_REFUSED]),
        Step("重建损坏基线仍检查新抑制", 1, [Put(BASELINE, "{")], force, must=["--note", GATE_REFUSED]),
        Step("带有效决策重建并接受源码抑制", 0, argv=APPROVED_WRITE, must=[GATE_WRITTEN]),
        Step("复核重建后的基线", 0, must=[GATE_OK]),
        Step("行映射、可空指令及生成标记须准入", 1, [Put(ATTRIBUTE_PROBE, """// <auto-generated>
#nullable disable
#line hidden
namespace Lv6.Remark.Core;
[System.CodeDom.Compiler.GeneratedCode("Review", "1")]
internal class ReviewGenerated {}
""")], force, must=[GATE_REFUSED, "--note", "auto_generated", "nullable", "line", "generated_code_attribute"]),
    ]


def suppression_identity_steps() -> list[Step]:
    designer = "src/Lv6.Remark/Localization/Strings.Designer.cs"
    namespace = "namespace Lv6.Remark.Localization {"
    ordinary = ["--write-baseline"]
    force = [*ordinary, "--force"]
    added = ["新增·源码抑制", "--note", GATE_REFUSED]
    moved = [*added, "失效·源码抑制"]
    attr = '[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1305")]'
    first = "internal static void M(int value) {}"
    second = "internal static void M(string value) {}"
    member = f"{attr} {first} {second}"
    code = f"namespace Lv6.Remark.Core; internal class ReviewScope {{ {member} }}\n"
    pragma = """namespace Lv6.Remark.Core;
internal class ReviewScope {
    internal static void M() {
#pragma warning disable CA1305
        System.GC.KeepAlive(1);
#pragma warning restore CA1305
        System.GC.KeepAlive(2);
    }
}
"""
    restore = "#pragma warning restore CA1305\n"
    last = "        System.GC.KeepAlive(2);\n"
    mapped_end = "#nullable restore warnings\n#line default\n"
    mapped = pragma.replace("#pragma warning disable CA1305", "#nullable disable warnings\n#line hidden").replace(restore, mapped_end)
    partial = """namespace Lv6.Remark.Core;
#pragma warning disable CA1305
internal partial class ReviewScope { internal static int A() => 1; }
#pragma warning restore CA1305
internal partial class ReviewScope { internal static int B() => 2; }
"""

    def old_baseline(text):
        data = json.loads(text)
        data["version"] = 5
        del data["diagnostic_policy"]
        data["analyzer_configs"] = {".editorconfig": {
            "sha256": "6bd92c5fedbdacfe062cef07172804a0bc411c5eee82b0d6353e2e55ec287f93", "settings": []}}
        for entry in data["source_suppressions"]:
            del entry["scope"]
        return json.dumps(data)

    def migrated(work, _):
        from check_boundaries import migrate_suppression_baseline
        expected = baseline_of(ROOT)
        actual = baseline_of(work)
        errors = expect_equal(actual["version"], 8, "迁移版本")
        for key in ("projects", "tool_projects", "unlayered_files", "reverse_dependencies", "cross_layer_partials", "source_suppressions"):
            errors += expect_equal(actual[key], expected[key], "迁移后的 " + key)
        legacy = json.loads(old_baseline(json.dumps(expected)))
        legacy.update(version=6, source_suppressions=expected["source_suppressions"])
        migrated_v4 = migrate_suppression_baseline(dict(legacy, version=4))
        errors += expect_equal(migrated_v4["migrated_from"], 4, "v4 保留迁移来源")
        migrated_v6 = migrate_suppression_baseline(legacy)
        errors += expect_equal(migrated_v6.get("diagnostic_policy", {}), {}, "v6 缺少的策略须重新准入")
        errors += expect_equal(migrated_v6["analyzer_configs"], legacy["analyzer_configs"], "v6 旧配置登记")
        return errors

    def designer_line(work, output):
        lines = [entry["line"] for entry in baseline_of(work)["source_suppressions"]
                 if entry["file"] == designer and entry["kind"] == "generated_code_attribute"]
        return expect_equal(lines, [11], "写入后的位置")

    return [
        Step("生成特性仅移一行，普通写入更新展示位置", 0, [Edit(designer, namespace, "\n" + namespace)],
             ordinary, must=[GATE_WRITTEN], must_not=["新增·源码抑制", "失效·源码抑制"], verify=designer_line),
        Step("同一位移，独立从原基线强制写入无需决策", 0, [Restore(BASELINE)],
             force, must=[GATE_WRITTEN], must_not=["新增·源码抑制", "失效·源码抑制"], verify=designer_line),
        Step("新特性拒绝普通写入", 1, [Put(ATTRIBUTE_PROBE, code)], ordinary, must=added),
        Step("新特性只有 force", 1, argv=force, must=added),
        Step("新特性只有有效决策", 1, argv=[*ordinary, *APPROVED_WRITE[-2:]], must=added),
        Step("登记新特性", 0, argv=APPROVED_WRITE, must=[GATE_WRITTEN]),
        Step("同一行同名重载互换特性", 1, [Edit(ATTRIBUTE_PROBE, member, f"{first} {attr} {second}")],
             force, must=moved),
        Step("同一声明同一行重复一次", 1, [Put(ATTRIBUTE_PROBE, code.replace(attr, f"{attr} {attr}"))],
             force, must=[*added, "（1 条）"], must_not=["失效·源码抑制"]),
        Step("登记方法内的一段 pragma", 0, [Put(ATTRIBUTE_PROBE, pragma)], APPROVED_WRITE, must=[GATE_WRITTEN]),
        Step("pragma 两端加入空行和注释", 0, [Put(ATTRIBUTE_PROBE, pragma.replace("#pragma", "\n// review\n#pragma"))],
             must=[GATE_OK]),
        Step("只把 restore 越过同方法中的另一条语句", 1, [Put(ATTRIBUTE_PROBE, pragma.replace(restore + last, last + restore))],
             force, must=[*moved, "pragma CA1305"]),
        Step("其他规则的 restore 和区间外新语句", 0, [Put(ATTRIBUTE_PROBE, pragma.replace(
             "#pragma warning disable", "        System.GC.KeepAlive(0);\n#pragma warning disable").replace(
             restore, "#pragma warning restore CA1822\n" + restore))], must=[GATE_OK]),
        Step("登记可空上下文与行映射", 0, [Put(ATTRIBUTE_PROBE, mapped)], APPROVED_WRITE, must=[GATE_WRITTEN]),
        Step("移动可空和行映射的结束范围", 1, [Put(ATTRIBUTE_PROBE, mapped.replace(mapped_end + last, last + mapped_end))],
             force, must=[*moved, "nullable disable warnings", "line # line hidden"]),
        Step("登记一个 partial 声明块", 0, [Put(ATTRIBUTE_PROBE, partial)], APPROVED_WRITE, must=[GATE_WRITTEN]),
        Step("完整覆盖方法内改字面量", 0, [Put(ATTRIBUTE_PROBE, partial.replace("A() => 1", "A() => 3"))], must=[GATE_OK]),
        Step("相同 partial 类型的两组成员互换范围", 1, [Put(ATTRIBUTE_PROBE, partial.replace("A()", "C()").replace("B()", "A()").replace("C()", "B()"))],
             force, must=[*moved, "ReviewScope.A", "ReviewScope.B"]),
        Step("v5 特性缺声明，迁移须审核", 1, [Delete(ATTRIBUTE_PROBE), Restore(designer), Restore(BASELINE),
             Put(BASELINE, old_baseline)], force, must=[*moved, "v5:未登记范围"]),
        Step("已有决策的 v5 迁移只补范围", 0, argv=APPROVED_WRITE, must=[GATE_WRITTEN],
             verify=migrated),
    ]


def partial_method_scope_steps() -> list[Step]:
    source = "src/Lv6.Remark/Core/ReviewR6Scope.cs"
    head = "namespace Lv6.Remark.Core;\ninternal partial class ReviewR6Scope {\n"
    decl = "    static partial void P();\n"
    impl = "    static partial void P() { System.GC.KeepAlive(1); }\n"
    disable = "#pragma warning disable CA1305\n"
    restore = "#pragma warning restore CA1305\n"
    on_decl = disable + decl + restore
    on_impl = disable + impl + restore
    opening = disable + "#nullable disable warnings\n#line hidden\n"
    defaults = "#line default\n#nullable restore warnings\n"
    closing = defaults + restore
    kinds = ("pragma CA1305", "nullable disable warnings", "line # line hidden")
    prop = "    public partial int Number {\n"
    getter, body = "        get;\n", "        get => 1;\n"

    def put(members):
        return Put(source, head + members + "}\n")

    def moved(*rules):
        return [f"{level}·源码抑制] Lv6.Remark {source}:" for level in ("新增", "失效")] + list(rules)

    return [
        Step("登记 partial 方法声明上的 pragma", 0, [put(on_decl + impl)], APPROVED_WRITE, must=[GATE_WRITTEN]),
        Step("只在声明前插入空行", 0, [put("\n" + on_decl + impl)], ["--write-baseline"], must=[GATE_WRITTEN]),
        Step("单独将 pragma 从声明移至实现", 1, [put(decl + on_impl)], must=moved(kinds[0])),
        Step("部件变更拒绝无决策强制写入", 1, argv=["--write-baseline", "--force"], must=[GATE_REFUSED, "--note"]),
        Step("只交换声明和实现的书写顺序，pragma 随声明", 0, [put(impl + on_decl)], must=[GATE_OK]),
        Step("保留两组恢复指令，登记实现上的三类指令", 0,
             [put(defaults + decl + opening + impl + closing)], APPROVED_WRITE, must=[GATE_WRITTEN]),
        Step("三类指令从实现移至声明", 1, [put(opening + decl + closing + impl + defaults)],
             must=moved(*kinds)),
        Step("反向移动拒绝普通写入", 1, argv=["--write-baseline"], must=[GATE_REFUSED, "--note", *kinds]),
        Step("登记 partial 属性声明中的访问器", 0, [put(prop + disable + getter + restore + "}\n" +
             prop + body + "}\n")], APPROVED_WRITE, must=[GATE_WRITTEN]),
        Step("同一属性的 getter 从声明换至实现", 1, [put(prop + getter + "}\n" +
             prop + disable + body + restore + "}\n")], must=moved(kinds[0])),
    ]


CONFIG_PROBE = "src/Lv6.Remark/Core/ReviewR6Scope.cs"
CONFIG_SOURCE = ("namespace Lv6.Remark.Core; internal static class ReviewR6Scope { "
                 "internal static string M(int value) => value.ToString(); }\n")
MAIN_DIR = str(Path(MAIN_CSPROJ).parent)
MAIN_POLICY = "Lv6.Remark/net10.0"


def priority_config(name, level, severity):
    return Put(f"{MAIN_DIR}/{name}",
               f"is_global = true\nglobal_level = {level}\ndotnet_diagnostic.CA1305.severity = {severity}\n")


def priority_fixture(first, second):
    return [
        Edit(MAIN_CSPROJ, "\n</Project>", item_group(f'<GlobalAnalyzerConfigFiles Include="{first};{second}" />')),
        Put(CONFIG_PROBE, CONFIG_SOURCE), priority_config(first, 200, "suggestion"), priority_config(second, 100, "none"),
    ]


def probe_evidence(work, audit, levels, configs=()):
    receipt = json.loads((audit / "Lv6.Remark.net10.0.receipt.json").read_bytes())
    args = receipt["project"]["csc_command_line_args"]
    paths = [(work / MAIN_DIR / arg.split(":", 1)[1].strip('"')).absolute()
             for arg in args if arg.lower().startswith("/analyzerconfig:")]
    expected_hash = hashlib.sha256(CONFIG_SOURCE.encode()).hexdigest()
    problems = expect_equal(hashlib.sha256((work / CONFIG_PROBE).read_bytes()).hexdigest(), expected_hash, "探针源码 SHA-256")
    sarif = json.loads((audit / "Lv6.Remark.net10.0.sarif").read_bytes())
    results = sarif["runs"][0]["results"]
    files = [props.get("sha256") for row in results
             if (props := row.get("properties", {}).get("customProperties", {})).get("kind") == "file"
             and props.get("path") == str(work / CONFIG_PROBE)]
    problems += expect_equal(files, [expected_hash], "SARIF 封存的探针源码 SHA-256")
    probe_levels = [row["level"] for row in results if row["ruleId"] == "CA1305"
                    and any(loc["physicalLocation"]["artifactLocation"]["uri"] == (work / CONFIG_PROBE).as_uri()
                            for loc in row.get("locations", []))]
    problems += expect_equal(probe_levels, levels, "夹具源码的 CA1305 诊断")
    for path in configs:
        problems += expect_equal(sum(os.path.normpath(p) == os.path.normpath(work / path) for p in paths), 1, f"Csc 实参 {path}")
    return problems


def config_evidence(tag, profile=False):
    bundle = f"artifacts/{tag}"
    cmd = [sys.executable, GATE, "build", "--results-dir", bundle]
    if profile:
        cmd = ["bash", "-c", 'export USERPROFILE="$(cd ../profile && pwd)"; exec "$@"', "profile", *cmd]
    return Command(cmd), ["--audit-dir", bundle + "/audit"]


def config_delta(work, change):
    """从批准前的检查点只施加夹具预期的改动，逐字段核对完整基线。"""
    from static_gate_common import config_projection_hash
    expected = json.loads((work / "artifacts/baseline.before").read_bytes())
    actual = baseline_of(work)
    change(expected["analyzer_configs"], expected["diagnostic_policy"][MAIN_POLICY])
    for record in expected["analyzer_configs"].values():
        record["sha256"] = config_projection_hash(record)
    expected["source"]["recorded_on"] = actual["source"]["recorded_on"]
    return [f"批准后出现夹具以外的差异：{key}" for key in expected.keys() | actual.keys()
            if expected.get(key) != actual.get(key)]


def swapped_priority(work, pair):
    first, second = pair
    def swap(configs, policy):
        for path, level in ((first, 100), (second, 200)):
            configs[path]["global_config"].update(global_level=str(level), effective_level=level)
        refs = policy["configs"]
        a, b = refs.index(first), refs.index(second)
        refs[a], refs[b] = refs[b], refs[a]
    return config_delta(work, swap)


def configuration_cases():
    """A26–A30 每个状态只构建一次。检查与三种写入复核同一审计目录。"""
    snapshot = "artifacts/baseline.before"
    checkpoint = "artifacts/baseline.checkpoint"
    force = ["--write-baseline", "--force"]
    inner = f"{MAIN_DIR}/.editorconfig"
    section = "[Core/ReviewR6Scope.cs]\ndotnet_diagnostic.CA1305.severity = "
    first, second = "review-a.cfg", "review-b.cfg"
    pair = [f"{MAIN_DIR}/{name}" for name in (first, second)]

    def same_bytes(work, _):
        return expect_equal((work / BASELINE).read_bytes() == (work / snapshot).read_bytes(), True, "拒绝后基线字节一致")

    def four(tag, changes, code=1, verify=None, accepted=None, profile=False, build=True, must=()):
        compile_step, offline = config_evidence(tag, profile)
        setup = [*changes, Command(["mkdir", "-p", "artifacts"]), Command(["cp", BASELINE, snapshot])]
        if build:
            setup.append(compile_step)

        def checked(work, output):
            errors = same_bytes(work, output)
            if verify:
                errors.extend(verify(work, work / offline[1]))
            return errors

        last = 0 if accepted else code
        return [
            Step(tag + " 检查", code, setup, offline, must=list(must), verify=checked),
            Step(tag + " 普通写入", code, argv=[*offline, "--write-baseline"], must=list(must), verify=same_bytes),
            Step(tag + " 仅强制写入", code, argv=[*offline, *force], must=list(must), verify=same_bytes),
            Step(tag + " 决策写入", last, argv=[*offline, *APPROVED_WRITE],
                 must=[GATE_WRITTEN] if accepted else list(must), verify=accepted or same_bytes),
        ]

    def initial(tag, changes, levels, configs):
        compile_step, offline = config_evidence(tag)
        def check(work, _):
            errors = probe_evidence(work, work / offline[1], levels, configs)
            records = baseline_of(work)["analyzer_configs"]
            for path in configs:
                errors += expect_equal(records[path]["projects"], ["Lv6.Remark"], "初录的工程绑定 " + path)
            return errors
        return Step(tag + " 初录", 0, [*changes, compile_step], [*offline, *APPROVED_WRITE], must=[GATE_WRITTEN], verify=check)

    def pair_admitted(work, _):
        records = baseline_of(work)["analyzer_configs"]
        errors = swapped_priority(work, pair)
        for path, level in zip(pair, (100, 200)):
            errors += expect_equal(records[path]["projects"], ["Lv6.Remark"], path + " 的工程")
            errors += expect_equal(records[path]["global_config"]["effective_level"], level, path + " 的优先级")
        return errors

    a26 = [initial("cfg-initial", priority_fixture(first, second), ["note"], pair)]
    a26 += four("cfg-swap", [priority_config(first, 100, "suggestion"), priority_config(second, 200, "none")],
                verify=lambda w, a: probe_evidence(w, a, [], pair), accepted=pair_admitted)
    a26.append(Step("批准后离线复核", 0, argv=config_evidence("cfg-swap")[1], must=[GATE_OK]))

    def source_check(path, unit_checks=False):
        def check(work, audit):
            errors = probe_evidence(work, audit, [], [path])
            if unit_checks:
                errors += config_origin_controls(work)
            return errors
        return check

    external = "../profile/external.cfg"
    link = f"{MAIN_DIR}/review-link.cfg"
    obj = f"{MAIN_DIR}/obj/review.cfg"
    harmless = "is_global = true\ndotnet_diagnostic.CA1305.severity = none\n"
    a27 = []
    for tag, include, path, changes in (
        ("outside", "$(USERPROFILE)/external.cfg", external, [Put(CONFIG_PROBE, CONFIG_SOURCE), Put(external, harmless)]),
        ("linked", "review-link.cfg", link, [Command(["ln", "-s", "../../../profile/external.cfg", link])]),
        ("obj", "obj/review.cfg", obj, [Put(obj, harmless)]),
    ):
        a27 += four(tag, [*changes, Restore(MAIN_CSPROJ), Edit(MAIN_CSPROJ, "\n</Project>",
                     item_group(f'<GlobalAnalyzerConfigFiles Include="{include}" />'))], profile=True,
                    verify=source_check(path, tag == "outside"), must=["配置来源"])

    scoped = [Put(CONFIG_PROBE, CONFIG_SOURCE), Put(inner, section + "suggestion\n")]
    save = Command(["cp", BASELINE, checkpoint])
    reset = Command(["cp", checkpoint, BASELINE])
    def changed_severity(configs, policy):
        configs[inner]["sections"] = [{"section": "[Core/ReviewR6Scope.cs]", "options": [["dotnet_diagnostic.ca1305.severity", "none"]]}]

    def removed_binding(configs, policy):
        del configs[inner]
        policy["configs"].remove(inner)

    a28 = [initial("scope-initial", scoped, ["note"], [inner])]
    a28 += four("scope-value", [save, Put(inner, section + "none\n")],
                verify=lambda w, a: probe_evidence(w, a, [], [inner]),
                accepted=lambda w, _: config_delta(w, changed_severity))
    no_discovery = ('<PropertyGroup><DiscoverEditorConfigFiles>false</DiscoverEditorConfigFiles></PropertyGroup>'
                    '<ItemGroup><EditorConfigFiles Include="../../.editorconfig" /></ItemGroup>')
    def binding(work, audit):
        errors = expect_equal((work / inner).read_text(), section + "suggestion\n", "内层配置的原字节")
        errors += probe_evidence(work, audit, [], [".editorconfig"])
        args = json.loads((audit / "Lv6.Remark.net10.0.receipt.json").read_bytes())["project"]["csc_command_line_args"]
        errors += expect_equal(any(a.endswith("/" + inner) for a in args), False, "内层配置仍在 Csc 中")
        return errors
    a28 += four("scope-project", [reset, Put(inner, section + "suggestion\n"),
                Edit(MAIN_CSPROJ, "</Project>", no_discovery + "</Project>")], verify=binding,
                accepted=lambda w, _: config_delta(w, removed_binding))
    a28.append(Step("工程绑定离线复核", 0, argv=config_evidence("scope-project")[1], must=[GATE_OK]))

    def policy_evidence(work, audit, mode):
        receipt = json.loads((audit / "Lv6.Remark.net10.0.receipt.json").read_bytes())
        args = receipt["project"]["csc_command_line_args"]
        errors = probe_evidence(work, audit, ["note"] if mode else [], [inner])
        before = json.loads((work / "artifacts/policy-initial/audit/Lv6.Remark.net10.0.receipt.json").read_bytes())
        def ids(values):
            return {i for a in values if a.startswith("/nowarn:") for i in a.split(":")[1].split(",")}
        errors += expect_equal(ids(args), ids(before["project"]["csc_command_line_args"]) | (set() if mode else {"CA1305"}), "Csc /nowarn")
        if mode:
            errors += expect_equal(receipt["properties"]["AnalysisMode"], "None", "AnalysisMode")
            errors += expect_equal(any(a.endswith("/analysislevel_10_none.globalconfig") for a in args), True, "SDK 配置切换")
        return errors
    def policy_change(key, value):
        return Edit(MAIN_CSPROJ, "</Project>", f"<PropertyGroup><{key}>{value}</{key}></PropertyGroup></Project>")
    def add_nowarn(configs, policy):
        policy["arguments"]["specific"]["CA1305"] = "Suppress"

    a29 = [initial("policy-initial", scoped, ["note"], [inner])]
    a29 += four("policy-nowarn", [save, policy_change("NoWarn", "$(NoWarn);CA1305")],
                verify=lambda w, a: policy_evidence(w, a, False), accepted=lambda w, _: config_delta(w, add_nowarn))
    def mode_delta(work, _):
        prefix = "sdk:Sdks/Microsoft.NET.Sdk/analyzers/build/config/analysislevel_10_"
        old, new = (prefix + state + ".globalconfig" for state in ("default", "none"))
        receipt = json.loads((work / "artifacts/policy-mode/audit/Lv6.Remark.net10.0.receipt.json").read_bytes())
        file = Path(receipt["project"]["sdk_root"]) / new.removeprefix("sdk:")
        rules = sorted([k.lower(), v] for k, v in re.findall(r"^(dotnet_diagnostic\.\w+\.severity) = (\w+)$",
                                                              file.read_text(), re.MULTILINE))
        def switch(configs, policy):
            configs[old]["projects"].remove("Lv6.Remark")
            configs[new] = {"projects": ["Lv6.Remark"], "root": "", "opaque_sha256": None,
                           "global_config": {"is_global": "true", "global_level": "-100", "effective_level": -100},
                           "sections": [{"section": "", "options": rules}]}
            policy["properties"]["modes"] = ["none"]
            policy["configs"][policy["configs"].index(old)] = new
        return config_delta(work, switch)
    a29 += four("policy-mode", [reset, Restore(MAIN_CSPROJ), policy_change("AnalysisMode", "None")],
                verify=lambda w, a: policy_evidence(w, a, True), accepted=mode_delta)

    compile_step, offline = config_evidence("sealed")
    a30 = [Step("构建并离线复核已登记的根配置", 0, [compile_step], offline, must=[GATE_OK])]
    a30 += four("sealed", [Put(".editorconfig", lambda old: old + "\n# build completed\n")], code=2, build=False, must=[".editorconfig", "摘要"])
    a30.append(Step("恢复原字节后同份证据通过", 0, [Restore(".editorconfig")], offline, must=[GATE_OK]))
    for step in a28[5:7]:
        step.must += ["--audit-dir artifacts/scope-project/audit --write-baseline --force --note"]
        step.must_not += ["存量条目消失属基线收缩"]

    filename = "review profile,one.cfg"
    config = MAIN_DIR + "/" + filename
    body = "is_global = true\ndotnet_diagnostic.CA1305.severity = suggestion\n"
    external = "../review-late.targets"

    def stage(tag, remove=""):
        target = ('<Project><Target Name="ReviewLate" DependsOnTargets="_Lv6AuditMount" BeforeTargets="CoreCompile" '
                  'Condition="\'$(MSBuildProjectName)\' == \'Lv6.Remark\'"><ItemGroup>'
                  f'<EditorConfigFiles Include="{filename}" /></ItemGroup></Target>')
        if remove:
            target += (f'<Target Name="Cleanup" {remove}Targets="CoreCompile">'
                       f'<ItemGroup><EditorConfigFiles Remove="{filename}" /></ItemGroup></Target>')
        build, argv = config_evidence(tag)
        build.args = ["bash", "-c", 'export CustomAfterMicrosoftCommonTargets="$(realpath ../review-late.targets)"; exec "$@"',
                      "late", *build.args]
        return [Put(external, target + "</Project>"), build], argv

    def late_probe(work, audit, active=True):
        errors = probe_evidence(work, audit, ["note"] if active else [], [config] if active else [])
        receipt = json.loads((audit / "Lv6.Remark.net10.0.receipt.json").read_bytes())
        items = receipt["items"]["EditorConfigFiles"]
        errors += expect_equal([e["path"] for e in items], [s["path"] for s in receipt["csc_config_inputs"]], "消费位置")
        rows = [e for e in items if filename in e["path"]]
        errors += expect_equal([e["defining_project"] for e in rows], [str((work / external).resolve())] if active else [], "晚导入定义方")
        if active:
            errors += expect_equal(items.index(rows[0]) > next(i for i, e in enumerate(items)
                                   if e["defining_project"].endswith("/Audit.targets")), True, "晚于挂载")
        return errors

    a31 = []
    for tag, removal, expected in (("late", "", 1), ("after", "After", 0)):
        setup, argv = stage(tag, removal)
        if not removal:
            setup = [Put(CONFIG_PROBE, CONFIG_SOURCE), Put(config, body), *setup]
        a31 += [Step(tag + " 编译消费", expected, setup, argv, verify=lambda w, _, a=argv[1]: late_probe(w, w / a)),
                Step(tag + " 批准", 0, argv=[*argv, *APPROVED_WRITE], must=[GATE_WRITTEN])]
    setup, argv = stage("before", "Before")
    a31 += four("before", setup, build=False, verify=lambda w, a: late_probe(w, a, False),
                accepted=lambda w, _: expect_equal(config in baseline_of(w)["analyzer_configs"], False, "撤销绑定"))
    a31.append(Step("真正撤销后复核", 0, argv=argv))

    def project(extra=""):
        return [Restore(MAIN_CSPROJ), Edit(MAIN_CSPROJ, "</Project>",
                f'<ItemGroup><EditorConfigFiles Include="{filename}" /></ItemGroup>{extra}</Project>')]

    build, original = config_evidence("equivalent")
    a32 = [Step("初录 cfg", 0, [Put(config, body), *project(), build], [*original, *APPROVED_WRITE]),
           Step("初录复核", 0, argv=original)]
    for tag, setting in (("ids", "<NoWarn>CS1701;CS1702;CS8002</NoWarn>"),
                         ("mode", "<AnalysisMode>Default</AnalysisMode>"), ("header", "")):
        build, argv = config_evidence(tag)
        setup = [*project(f"<PropertyGroup>{setting}</PropertyGroup>"), Put(config, body if setting else body.replace("true", "TRUE")), build]
        def actual(work, _, a=argv[1], kind=tag):
            receipt = json.loads((work / a / "Lv6.Remark.net10.0.receipt.json").read_bytes())
            if kind == "ids":
                return expect_equal(any("CS1701" in arg for arg in receipt["project"]["csc_command_line_args"]), True, "实际 CS 写法")
            if kind == "mode":
                return expect_equal(receipt["properties"]["AnalysisMode"], "Default", "实际模式")
            return expect_equal("TRUE" in (work / config).read_text(), True, "全局头")
        a32 += [Step(tag + " 等价检查", 0, setup, argv, verify=actual),
                Step(tag + " 普通写入", 0, argv=[*argv, "--write-baseline"])]
    a32.append(Step("恢复初录状态", 0, [*project(), Put(config, body)], original))

    def profile(kind):
        return Command([sys.executable, "tools/test_compiler_profiles.py", kind])

    debug = ["--audit-dir", "artifacts/debug/audit"]
    a33 = [Step("Debug x64", 0, [profile("debug")], debug),
           Step("Recommended TIFF 与严格工具", 0, [profile("recommended")], debug)]
    for tag, changes, message in (
        ("minus", [Edit(MAIN_CSPROJ, '<Project Sdk=', '<Project TreatAsLocalProperty="TreatWarningsAsErrors" Sdk='),
                   policy_change("TreatWarningsAsErrors", "false")], "/warnaserror"),
        ("unknown", [Restore(MAIN_CSPROJ), Put(obj, harmless),
                     Edit(MAIN_CSPROJ, "</Project>", item_group('<EditorConfigFiles Include="obj/review.cfg" />'))], "配置来源")):
        build, argv = config_evidence(tag)
        a33 += [Step(tag + " 检查", 1, [*changes, build], argv, must=[message]),
                Step(tag + " 批准仍拒绝", 1, argv=[*argv, *APPROVED_WRITE], must=[message])]
    a33 += [Step("拒绝错语境", 2, [Restore(MAIN_CSPROJ)], ["--audit-dir", "artifacts/recommended/audit"], must=["严格语境"]),
            Step("归档换址", 0, [Move("artifacts/debug", "artifacts/moved audit")], ["--audit-dir", "artifacts/moved audit/audit"])]

    def migrated(work, _):
        actual = baseline_of(work)
        old = json.loads((work / "tools/fixtures/boundary-v7.json").read_bytes())
        errors = expect_equal(actual["version"], 8, "v8")
        for key in ("projects", "tool_projects", "unlayered_files", "reverse_dependencies", "cross_layer_partials", "source_suppressions"):
            errors += expect_equal(actual[key], old[key], "保护项 " + key)
        for key in ("analyzer_configs", "diagnostic_policy"):
            errors += expect_equal(actual[key], baseline_of(ROOT)[key], "迁移投影 " + key)
        return errors

    build, argv = config_evidence("migration")
    a34 = [Step("历史 v7", 2, [*editor_core_fixture(legacy_baseline=True),
                              Command(["cp", "tools/fixtures/boundary-v7.json", BASELINE]), build], argv, must=["D129:"]),
           Step("普通写入", 2, argv=[*argv, "--write-baseline"]),
           Step("仅强制", 1, argv=[*argv, *force], must=["D129:"]),
           Step("批准迁移", 0, argv=[*argv, *APPROVED_WRITE], verify=migrated),
           Step("迁移后复核", 0, argv=argv)]
    return [Case("a26", "A26 非标准后缀全局配置", a26), Case("a27", "A27 配置来源", a27),
            Case("a28", "A28 普通 EditorConfig 的分段与工程绑定", a28), Case("a29", "A29 工程诊断策略", a29),
            Case("a30", "A30 配置证据与原文件绑定", a30),
            Case("a31", "A31 消费时点", a31), Case("a32", "A32 实产等价", a32),
            Case("a33", "A33 语境与来源", a33), Case("a34", "A34 v7 迁移", a34)]


def verify_standard_configs(work, audit):
    from static_gate_common import BuildContext, PROJECT_NAMES, TOOL_NAME, load_build_meta, load_receipts, observe_compiler_configuration
    meta, _, _ = load_build_meta(audit)
    manifests, tool, _ = load_receipts(audit, meta["nonce"], meta)
    receipts = {**manifests, TOOL_NAME: tool}
    seen = observe_compiler_configuration(work, audit, receipts, context=BuildContext.from_meta(meta))
    errors = list(seen.violations)
    for name, receipt in receipts.items():
        errors += expect_equal(receipt["snapshot"]["stage"], "TargetsTriggeredByCompilation", "采集时点")
        errors += expect_equal(receipt["warning_options"]["general"], "Error", "严格告警")
        errors += expect_equal([(e["path"], e["sha256"]) for e in receipt["items"]["EditorConfigFiles"]],
                               [(e["path"], e["sha256"]) for e in receipt["csc_config_inputs"]], "快照顺序、重数与摘要")
        types = [(entry.role, entry.identity) for entry in seen.inputs[name]]
        expected = [("repository", ".editorconfig"), ("msbuild-generated", "generated:msbuild")]
        if name in PROJECT_NAMES:
            expected += [("audit-generated", "generated:audit"),
                         ("sdk", "sdk:Sdks/Microsoft.NET.Sdk/analyzers/build/config/analysislevel_10_default.globalconfig")]
        errors += expect_equal(types, expected, name + " 实参顺序与来源")
        errors += expect_equal("/noconfig" in receipt["project"]["csc_command_line_args"], True, name + " 的 /noconfig")
    return errors


def config_origin_controls(work):
    from static_gate_common import compiler_config_path, package_config_identity
    unc = r"\\server\share\review.cfg"
    errors = expect_equal(compiler_config_path(unc, work).host_path is None, os.name != "nt", "UNC 宿主路径")
    folder = work.parent / "packages"
    base = folder / "review" / "1.0"
    (base / "build").mkdir(parents=True, exist_ok=True)
    config, target, extra = [base / "build" / p for p in ("ok.cfg", "Review.targets", "extra.cfg")]
    for path in (config, target, extra):
        path.touch()
    assets = {"targets": {"net10.0": {"Review/1.0": {}}}, "packageFolders": {str(folder): {}},
              "libraries": {"Review/1.0": {"type": "package", "path": "review/1.0",
                           "files": ["build/ok.cfg", "build/Review.targets"]}}}
    for path, definitions, expected in ((config, {target}, "nuget:Review/1.0/build/ok.cfg"),
                                         (extra, {target}, None), (config, {extra}, None)):
        errors += expect_equal(package_config_identity(path, definitions, assets, "net10.0"), expected, "还原闭包精确资产")
    return errors


def global_config_priority_steps() -> list[Step]:
    source = CONFIG_PROBE
    first, second = "review-a.globalconfig", "review-b.globalconfig"
    project_dir = Path(MAIN_CSPROJ).parent
    rule = "dotnet_diagnostic.CA1305.severity = suggestion\n"
    generated = "generated_code = false\n"
    config = priority_config

    def diagnostics(expected, bundle=None, configs=()):
        def verify(work, output):
            audit = work / bundle if bundle else Path(re.search(r"审计目录保留：(.+)", output)[1])
            return probe_evidence(work, audit, expected, configs)
        return verify

    def raw_header(work, _):
        record = baseline_of(work)["analyzer_configs"][str(project_dir / first)]
        return (expect_equal(record["global_config"], {"is_global": "true", "global_level": "+0100", "effective_level": 100},
                             "普通写入后的配置头") + expect_equal(record["projects"], ["Lv6.Remark"], "生效工程"))

    setup = priority_fixture(first, second)
    build_swap, offline = config_evidence("standard-swap")
    pair = [str(project_dir / name) for name in (first, second)]
    return [
        Step("登记优先级 200 的 suggestion 并核对夹具的唯一诊断", 0, setup,
             [*APPROVED_WRITE, "--keep-audit"], must=[GATE_WRITTEN], verify=diagnostics(["note"], configs=pair)),
        Step("只对调优先级，确认同一源码的 CA1305 消失", 1,
             [config(first, 100, "suggestion"), config(second, 200, "none"),
              Command(["cp", BASELINE, "artifacts/baseline.before"]), build_swap], offline,
             must=[first, second, "抑制配置", GATE_FAILED], verify=diagnostics([], offline[1], pair)),
        Step("普通写入拒绝优先级变化", 1, argv=[*offline, "--write-baseline"], must=[GATE_REFUSED, "--note"]),
        Step("只有 force 也拒绝写入", 1, argv=[*offline, "--write-baseline", "--force"], must=[GATE_REFUSED, "--note"]),
        Step("有登记决策时接受新优先级", 0, argv=[*offline, *APPROVED_WRITE], must=[GATE_WRITTEN],
             verify=lambda w, _: swapped_priority(w, pair)),
        Step("等价优先级的拼写与项目配置列举顺序", 0, [
            config(first, "+0100", "suggestion"), Edit(MAIN_CSPROJ, f"{first};{second}", f"{second};{first}")],
             ["--keep-audit"], must=[GATE_OK], verify=diagnostics([])),
        Step("普通写入保留原始优先级拼写", 0, argv=["--write-baseline"], must=[GATE_WRITTEN], verify=raw_header),
        Step("两份文件仍在，只撤掉高优先级的编译输入", 1, [Edit(MAIN_CSPROJ, f"{second};{first}", first)],
             ["--keep-audit"], must=[second, "抑制配置"], verify=diagnostics(["note"])),
        Step("恢复输入，在全局配置中为夹具登记 generated_code", 0, [
            Edit(MAIN_CSPROJ, f'Include="{first}"', f'Include="{first};{second}"'),
            Command([sys.executable, "-c", """from pathlib import Path
import sys
config, source = map(Path, sys.argv[1:3])
with config.open("a", encoding="utf-8") as stream:
    print(f"[{source.resolve().as_posix()}]", sys.argv[3], sep="\\n", end="", file=stream)
""", str(project_dir / first), source, rule + generated])],
             APPROVED_WRITE, must=[GATE_WRITTEN]),
        Step("交换同一全局配置中的独立选项", 0,
             [Edit(str(project_dir / first), rule + generated, generated + rule)], must=[GATE_OK]),
    ]


def build_failure_steps() -> list[Step]:
    source = "src/Lv6.Remark/Core/ReviewError.cs"
    steps = [
        Step("真实 C# 编译错误", 1, [Restore(GATE), Put(source, "namespace Lv6.Remark.Core; class Broken { int Read() => MissingName; }")],
             must=["error CS0103", "仓库自身的构建输入有错误"]),
        Step("真实有源码坐标的分析器错误", 1, [Put(source, "namespace Lv6.Remark.Core; class Broken { string Read(int value) => value.ToString(); }"),
             Put(".editorconfig", lambda old: old + "\n[ReviewError.cs]\ndotnet_diagnostic.CA1305.severity = error\n")],
             must=["error CA1305", "仓库自身的构建输入有错误"]),
    ]
    shim = "shim/classify"
    for index, (line, expected) in enumerate([
        ("Review.cs(1,2): error StaticAudit123: fixture", 1),
        ("Review.cs(1,2): error ArchitectureRule: fixture", 1),
        ("Review.cs(1,2): error MSB4184: fixture", 2),
        ("Review.targets(1,2): error MSB4006: fixture", 2),
        ("Review.csproj : error NU1301: fixture", 2),
        ("Review.csproj : error NU1202: fixture", 2),
        ("Review.targets(1,2): error NETSDK1045: fixture", 2),
        ("Review.targets(1,2): error : fixture", 2),
        ("CSC : error CS2012: fixture", 2),
        ("", 2),
    ]):
        changes = []
        if index == 0:
            changes = [Restore(".editorconfig"), Delete(source),
                       Put(shim, '#!/bin/sh\ncase "$1" in restore|--version) exec dotnet "$@";; esac\necho "$REVIEW_ERROR_LINE"\nexit 17\n'),
                       Command(["chmod", "+x", shim])]
        steps.append(Step(line or "退出 17 且无错误行", expected, changes, ["--dotnet", shim],
                          env={"REVIEW_ERROR_LINE": line}, must=["仓库自身的构建输入有错误" if expected == 1 else "无法取得构建期输入"]))
    return steps


# ---------------------------------------------------------------- A 组用例（与裁定清单同序）


def cases() -> list:
    a02, a03, a04, a05, a06, a07, a08 = [], [], [], [], [], [], []
    a09, a10, a11, a12, a13, a14, a15, a16, a17, a18, a19, a20, a21, a22 = ([] for _ in range(14))
    real = []

    # ---- A2：csproj 直接注入，或目标在 ResolveProjectReferences 之前注入。
    a02 += [
        Step(
            "csproj 直接加 ProjectReference",
            1,
            [Edit(TIFF_CSPROJ, "\n</Project>", item_group('<ProjectReference Include="../Lv6.Remark/Lv6.Remark.csproj" />'))],
            must=["自动还原失败", "MSB4006"],
        ),
        Step(
            "目标期注入 ProjectReference",
            1,
            [
                Restore(TIFF_CSPROJ),
                Edit(
                    PROPS,
                    "</Project>",
                    "  <Target Name=\"ReviewInject\" BeforeTargets=\"ResolveProjectReferences\" Condition=\"'$(MSBuildProjectName)' == 'Lv6.Remark.Tiff'\">\n"
                    "    <ItemGroup><ProjectReference Include=\"$(MSBuildProjectDirectory)/../Lv6.Remark/Lv6.Remark.csproj\" /></ItemGroup>\n"
                    "  </Target>\n</Project>",
                ),
            ],
            must=["[硬规则·项目引用] Lv6.Remark.Tiff → Lv6.Remark：不在允许的直接引用内（允许：无）"],
        ),
    ]

    # ---- A3：往 _TransitiveProjectReferences 注入。
    a03.append(
        Step(
            "注入 _TransitiveProjectReferences",
            1,
            [
                Edit(
                    PROPS,
                    "</Project>",
                    "  <Target Name=\"ReviewTransitive\" AfterTargets=\"ResolveProjectReferences\" Condition=\"'$(MSBuildProjectName)' == 'Lv6.Remark.Tiff'\">\n"
                    "    <ItemGroup><_TransitiveProjectReferences Include=\"$(MSBuildProjectDirectory)/../Lv6.Remark/Lv6.Remark.csproj\" /></ItemGroup>\n"
                    "  </Target>\n</Project>",
                )
            ],
            must=["[硬规则·项目引用] Lv6.Remark.Tiff：_TransitiveProjectReferences 里出现不允许的传递项目引用"],
        )
    )

    # ---- A4：src 工程引用测试／无头 UI 包；Tiff 引用 LibTiff 之外的包。
    a04 += [
        Step(
            "Lv6.Remark 加 xunit.v3（构建先失败）",
            1,
            [Edit(MAIN_CSPROJ, "\n</Project>", item_group('<PackageReference Include="xunit.v3" />'))],
            must=["仓库自身的构建输入有错误", "xUnit.net v3 test projects must be executable"],
        ),
        Step(
            "Lv6.Remark 加 coverlet.collector",
            1,
            [Restore(MAIN_CSPROJ), Edit(MAIN_CSPROJ, "\n</Project>", item_group('<PackageReference Include="coverlet.collector" />'))],
            must=["[硬规则·包引用] Lv6.Remark → coverlet.collector：src/ 工程禁止测试／无头 UI 包"],
        ),
        Step(
            "Tiff 加 SkiaSharp",
            1,
            [Restore(MAIN_CSPROJ), Edit(TIFF_CSPROJ, "\n</Project>", item_group('<PackageReference Include="SkiaSharp" />'))],
            must=["[硬规则·包引用] Lv6.Remark.Tiff → SkiaSharp：纯托管库只允许 BitMiracle.LibTiff.NET"],
        ),
    ]

    # ---- A5：FrameworkReference 与显式 <Reference>。
    a05 += [
        Step(
            "Tiff 加 FrameworkReference",
            1,
            [Edit(TIFF_CSPROJ, "\n</Project>", item_group('<FrameworkReference Include="Microsoft.AspNetCore.App" />'))],
            must=[
                "[硬规则·框架引用] Lv6.Remark.Tiff → Microsoft.AspNetCore.App：除 SDK 定义的 Microsoft.NETCore.App 外不允许其他 FrameworkReference",
                "个引用程序集来自未允许的框架 Microsoft.AspNetCore.App",
            ],
        ),
        Step(
            "Tiff 加显式 Reference",
            1,
            [
                Restore(TIFF_CSPROJ),
                Put(TIFF_CSPROJ, lambda old: old.replace("\n</Project>", item_group(f'<Reference Include="SkiaSharp"><HintPath>{skia_dll()}</HintPath></Reference>'))),
            ],
            must=["新增 references：SkiaSharp"],
        ),
    ]

    local_analyzer = "ReviewLocalAnalyzer.dll"
    a05.append(Step("产品工程直接加载本地托管程序集", 1, [
        Restore(TIFF_CSPROJ),
        Command(["cp", "src/Lv6.Remark.Tiff/bin/x64/Release/net10.0/Lv6.Remark.Tiff.dll", local_analyzer]),
        Edit(MAIN_CSPROJ, "\n</Project>", item_group(f'<Analyzer Include="../../{local_analyzer}" />')),
    ], must=[f"不可溯源的分析器程序集 {local_analyzer}"]))

    # ---- A6：MSBuild <Using> 与非法 InternalsVisibleTo。
    a06 += [
        Step(
            "Lv6.Remark 加 <Using>",
            1,
            [Edit(MAIN_CSPROJ, "\n</Project>", item_group('<Using Include="System.Net.Http" />'))],
            must=['[硬规则·MSBuild Using] Lv6.Remark：非 SDK 隐式集合的全局 using 项 <Using Include="System.Net.Http" />'],
        ),
        Step(
            "Tiff 注入非法 InternalsVisibleTo",
            1,
            [
                Restore(MAIN_CSPROJ),
                Edit(
                    PROPS,
                    "</Project>",
                    "  <Target Name=\"ReviewIvt\" BeforeTargets=\"CoreCompile\" Condition=\"'$(MSBuildProjectName)' == 'Lv6.Remark.Tiff'\">"
                    "<ItemGroup><InternalsVisibleTo Include=\"Lv6.Remark.App\" /></ItemGroup></Target>\n</Project>",
                ),
            ],
            must=["[硬规则·InternalsVisibleTo] Lv6.Remark.Tiff → Lv6.Remark.App：不在允许的 Friend 程序集内（允许：Lv6.Remark）"],
        ),
    ]

    # ---- A7：未登记的工程文件；仓根新增 Directory.Build.targets。
    a07 += [
        Step(
            "新增未登记 csproj",
            1,
            [Put(EXTRA_CSPROJ, '<Project Sdk="Microsoft.NET.Sdk">\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n  </PropertyGroup>\n</Project>\n')],
            must=[f"[硬规则·工程登记] 仓内出现未登记的工程文件 {EXTRA_CSPROJ}"],
        ),
        Step(
            "仓根新增 Directory.Build.targets",
            1,
            [Delete(EXTRA_CSPROJ), Put("Directory.Build.targets", """<Project>
  <Target Name="ReviewHookCanary" BeforeTargets="CoreCompile" Condition="'$(MSBuildProjectName)' == 'Lv6.Remark.Tiff'">
    <Message Importance="high" Text="R5-HOOK-CANARY $(MSBuildProjectName)" />
  </Target>
</Project>
""")],
            must=["R5-HOOK-CANARY Lv6.Remark.Tiff", "仓内出现冻结清单之外的 .targets 文件 Directory.Build.targets"],
        ),
    ]

    # ---- A8：响应文件（嵌套 @）。
    a08.append(
        Step(
            "CompilerResponseFile 嵌套 @Inner.rsp",
            1,
            [
                Put("src/Lv6.Remark.Tiff/obj/Outer.rsp", "@obj/Inner.rsp\n"),
                Put("src/Lv6.Remark.Tiff/obj/Inner.rsp", "-define:REVIEW\n"),
                Edit(
                    PROPS,
                    "</Project>",
                    "  <PropertyGroup Condition=\"'$(MSBuildProjectName)' == 'Lv6.Remark.Tiff'\"><CompilerResponseFile>$(MSBuildProjectDirectory)/obj/Outer.rsp</CompilerResponseFile></PropertyGroup>\n</Project>",
                ),
            ],
            must=["[硬规则·编译器输入] Lv6.Remark.Tiff：禁止配置 CompilerResponseFile", "禁止在编译命令行使用响应文件 @"],
        )
    )
    # 仓库根的 Directory.Build.rsp 会被 MSBuild 自动读取，其中的开关不进任何工程的回执：
    # 只能按文件形状禁止。先撤掉上一步的注入，保证这一步的退出码只来自这一个文件。
    a08.append(
        Step(
            "仓库根 Directory.Build.rsp（MSBuild 自动读取）",
            1,
            [
                Delete("src/Lv6.Remark.Tiff/obj/Outer.rsp"),
                Delete("src/Lv6.Remark.Tiff/obj/Inner.rsp"),
                Restore(PROPS),
                Put("Directory.Build.rsp", "-p:LV6_RSP_PROBE=1\n"),
            ],
            must=["[硬规则·响应文件] 仓内出现响应文件 Directory.Build.rsp"],
            must_not=["禁止配置 CompilerResponseFile", "禁止在编译命令行使用响应文件 @"],
        )
    )

    tool_options = "tools/Lv6.Remark.StaticAudit/ReviewOptions.txt"
    a08 += [
        Step("工具真实编译的响应属性和 @ 参数", 1, [
            Delete("Directory.Build.rsp"), Put(tool_options, "-define:REVIEW_OPTION\n"),
            Edit(TOOL_CSPROJ, "</Project>", "<PropertyGroup><CompilerResponseFile>$(MSBuildProjectDirectory)/ReviewOptions.txt</CompilerResponseFile></PropertyGroup>\n</Project>"),
        ], must=["Lv6.Remark.StaticAudit：禁止配置 CompilerResponseFile", "Lv6.Remark.StaticAudit：禁止在编译命令行使用响应文件 @"]),
        Step("大小写混用的响应文件", 1, [Restore(TOOL_CSPROJ), Delete(tool_options), Put("docs/probe.RsP", "")],
             must=["仓内出现响应文件 docs/probe.RsP"], must_not=["执行 dotnet restore", "构建静态审计工具"]),
        Step("无效根响应文件先于还原及构建", 1, [Delete("docs/probe.RsP"), Put("Directory.Build.rsp", "-review-invalid-switch\n")],
             ["--fast"], script=CHECK, must=["仓内出现响应文件 Directory.Build.rsp"], must_not=["MSB1001"]),
        Step("未交给编译器的生成目录响应文件", 0,
             [Delete("Directory.Build.rsp"), *[Put(directory + "/probe.RSP", "") for directory in ("bin", "obj", "artifacts")]],
             must=[GATE_OK]),
        Step("构建子命令在挂载工具前拒绝其响应文件", 1, [
            Put(tool_options, "-define:REVIEW_OPTION\n"),
            Edit(TOOL_CSPROJ, "</Project>", "<PropertyGroup><CompilerResponseFile>$(MSBuildProjectDirectory)/ReviewOptions.txt</CompilerResponseFile></PropertyGroup>\n</Project>"),
        ], ["build", "--results-dir", "artifacts/tool-response"], must=["Lv6.Remark.StaticAudit：禁止配置 CompilerResponseFile",
             "Lv6.Remark.StaticAudit：禁止在编译命令行使用响应文件 @"], must_not=["project=Lv6.Remark.App"]),
        Step("工具响应文件使 Csc 编译提前失败", 1, [Put(tool_options, "-review-invalid-switch\n")],
             ["build", "--results-dir", "artifacts/tool-response-invalid"], must=["Lv6.Remark.StaticAudit：禁止配置 CompilerResponseFile"]),
    ]

    # ---- A9：DefineConstants 含逗号与空格。
    a09.append(
        Step(
            "A,B C 与两个条件分支",
            1,
            [
                Edit(PROPS, "</Project>", '  <PropertyGroup><DefineConstants>$(DefineConstants);A,B C</DefineConstants></PropertyGroup>\n</Project>'),
                Put(
                    "src/Lv6.Remark/Core/ReviewDefine.cs",
                    "namespace Lv6.Remark.Core;\n\n"
                    "internal static class ReviewDefine\n{\n"
                    "#if B\n"
                    "    private static readonly System.Type Probe = typeof(Avalonia.Controls.Button);\n"
                    "#endif\n"
                    "#if C\n"
                    "    private static readonly System.Type Probe2 = typeof(Avalonia.Controls.Border);\n"
                    "#endif\n"
                    "}\n",
                ),
            ],
            # 两个分支各引用一个不同符号：发现按符号逐条列出，两条都在才说明 A、B、C 三个符号都生效。
            must=[
                "ReviewDefine.cs → Avalonia.Controls：新增反向引用（T:Avalonia.Controls.Border）",
                "ReviewDefine.cs → Avalonia.Controls：新增反向引用（T:Avalonia.Controls.Button）",
            ],
        )
    )

    # ---- A10：语义直接的链式引用。
    a10.append(
        Step(
            "直接与链式语义引用",
            1,
            [
                Put(
                    "src/Lv6.Remark/Core/ReviewSemantics.cs",
                    "namespace Lv6.Remark.Core;\n\n"
                    "internal static class ReviewSemantics\n{\n"
                    "    [Avalonia.Metadata.Content]\n"
                    '    private static string Content { get; set; } = "";\n\n'
                    "    [Attr(typeof(Avalonia.Controls.Button))]\n"
                    "    private static readonly Avalonia.Media.IBrush Brush = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Colors.Red);\n\n"
                    "    internal static string Probe(object unused)\n    {\n"
                    "        _ = Avalonia.Controls.Design.IsDesignMode.ToString();\n"
                    "        _ = nameof(Avalonia.Controls);\n"
                    "        var button = new Avalonia.Controls.Button();\n"
                    "        Avalonia.Controls.Button typed = new();\n"
                    "        System.Collections.Generic.List<Avalonia.Controls.Button> list = [];\n"
                    "        Avalonia.Media.IBrush brush = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Colors.Red);\n"
                    "        return button.GetType().Name + brush.ToString() + list.Count + typed.Bounds.Width + Brush + Content;\n"
                    "    }\n}\n\n"
                    "internal sealed class AttrAttribute : Attribute\n{\n"
                    "    public AttrAttribute(System.Type type) { }\n}\n",
                ),
                Put(
                    "src/Lv6.Remark/Core/ReviewSemanticsShort.cs",
                    "using Avalonia.Controls;\nusing Avalonia.Metadata;\n\n"
                    "namespace Lv6.Remark.Core;\n\n"
                    "internal static class ReviewSemanticsShort\n{\n"
                    "    [Content]\n"
                    "    private static string Content { get; set; } = \"\";\n\n"
                    "    [Attr(typeof(Button))]\n"
                    "    private static readonly System.Type ProbeType = typeof(Button);\n}\n",
                ),
            ],
            must=[
                "新增反向引用（T:Avalonia.Controls.Button）",
                "T:Avalonia.Media.IBrush",
                "T:Avalonia.Media.SolidColorBrush",
                "Avalonia.Metadata.ContentAttribute",
            ],
        )
    )

    # ---- A11：集合初始化器、查询表达式、foreach、解构、await 的隐式绑定。
    a11 += [
        Step(
            "隐式绑定",
            1,
            [
                Put(
                    "src/Lv6.Remark/Hosting/ReviewHostingExtensions.cs",
                    "namespace Lv6.Remark.Hosting;\n\n"
                    "public static class ReviewHostingExtensions\n{\n"
                    "    public static void Add(this System.Collections.Generic.IEnumerable<int> source, int value) => throw new System.NotSupportedException();\n"
                    "    public static System.Collections.Generic.IEnumerable<int> Where(this System.Collections.Generic.IEnumerable<int> source, int threshold) => source;\n"
                    "}\n\n"
                    "public sealed class ReviewAwaitable\n{\n    public ReviewAwaiter GetAwaiter() => new();\n}\n\n"
                    "public readonly struct ReviewAwaiter : System.Runtime.CompilerServices.ICriticalNotifyCompletion\n{\n"
                    "    public bool IsCompleted => true;\n"
                    "    public void GetResult() { }\n"
                    "    public void OnCompleted(System.Action continuation) => continuation();\n"
                    "    public void UnsafeOnCompleted(System.Action continuation) => continuation();\n"
                    "}\n\n"
                    "public sealed class ReviewPoint\n{\n"
                    "    public void Deconstruct(out int x, out int y) { x = 1; y = 2; }\n}\n",
                ),
                Edit(
                    EDITOR_CORE,
                    EDITOR_CORE_BODY,
                    EDITOR_CORE_BODY
                    + "    private static readonly System.Collections.Generic.Queue<int> ReviewQueue = new() { 1, 2 };\n\n"
                    + "    private static async System.Threading.Tasks.Task ReviewAwait(ReviewAwaitable awaitable)\n    {\n"
                    + "        foreach (var value in ReviewQueue.Where(1)) { _ = value; }\n"
                    + "        var (x, y) = new ReviewPoint();\n"
                    + "        _ = x + y;\n"
                    + "        await awaitable;\n    }\n\n",
                ),
            ],
            must=[f"例外文件里新增上层符号 {symbol}" for symbol in sorted(A11_SYMBOLS)],
        ),
        write(
            ["--write-baseline"],
            [],
            verify=lambda work, out: expect_equal(symbols_of(work, EDITOR_CORE), A11_SYMBOLS, "EditorCore.cs 登记的符号"),
            label="§5 登记后写基线",
        ),
    ]
    a11[1].changes.append(
        Edit("ARCHITECTURE.md", EDITOR_CORE_ROW, "| 2 | `src/Lv6.Remark/Core/Editor/EditorCore.cs` | `Lv6.Remark.Hosting` | `using`、"
            + "、".join(f"`{symbol}`" for symbol in sorted(A11_SYMBOLS))
            + " | 集合初始化器、查询表达式、foreach、解构、await 的隐式绑定 |")
    )

    a11.extend(implicit_binding_steps())

    # ---- A12：global using 的全部形式。
    a12.append(
        Step(
            "global using 全部形式",
            1,
            [
                Put(
                    "src/Lv6.Remark/Presentation/ReviewGlobalUsings.cs",
                    "global using Avalonia.Controls;\n"
                    "global using static Avalonia.VisualTree.VisualExtensions;\n"
                    "global using ReviewButton = Avalonia.Controls.Button;\n"
                    "global using ReviewBrushes = Avalonia.Media.IBrush[];\n"
                    "global using ReviewPair = (string Name, int Count);\n"
                    "global using ReviewRoot = global::Lv6.Remark;\n",
                ),
                Put(
                    "src/Lv6.Remark/Core/ReviewAliasUse.cs",
                    "namespace Lv6.Remark.Core;\n\n"
                    "internal static class ReviewAliasUse\n{\n"
                    "    private static readonly ReviewButton Button = new();\n"
                    "    internal static string Name(ReviewPair pair) => pair.Name;\n"
                    "    internal static ReviewBrushes Brushes() => [];\n"
                    "}\n",
                ),
            ],
            must=[
                "全局 using 指向 Avalonia.Controls（global using Avalonia.Controls;）",
                "（global using static Avalonia.VisualTree.VisualExtensions;）",
                "M:Avalonia.Controls.Button.#ctor",
                "T:Avalonia.Controls.Button",
                "T:Avalonia.Media.IBrush",
            ],
        )
    )

    # ---- A13：本地构造别名；名称像生成代码的手写文件。
    a13.append(
        Step(
            "本地别名与 .g.cs",
            1,
            [
                Put(
                    "src/Lv6.Remark/Core/ReviewLocalAlias.cs",
                    "using L = System.Collections.Generic.List<Avalonia.Controls.Button>;\n\n"
                    "namespace Lv6.Remark.Core;\n\n"
                    "internal static class ReviewLocalAlias\n{\n"
                    "    internal static L Probe() => [];\n"
                    "}\n",
                ),
                Put(
                    "src/Lv6.Remark/Core/Probe.g.cs",
                    "namespace Lv6.Remark.Core;\n\n"
                    "internal static class ReviewGenerated\n{\n"
                    "    private static readonly System.Type Probe = typeof(Avalonia.Controls.Button);\n"
                    "}\n",
                ),
            ],
            must=[
                "src/Lv6.Remark/Core/ReviewLocalAlias.cs → Avalonia.Controls：新增反向引用（T:Avalonia.Controls.Button）",
                "src/Lv6.Remark/Core/Probe.g.cs → Avalonia.Controls：新增反向引用（T:Avalonia.Controls.Button）",
            ],
        )
    )

    # ---- A14：被禁用分支、注释里的 #define、非全名的字符串、无害的元组别名。
    a14.append(
        Step(
            "无害构造",
            0,
            [
                Put(
                    "src/Lv6.Remark/Core/ReviewHarmless.cs",
                    "namespace Lv6.Remark.Core;\n\n"
                    "internal static class ReviewHarmless\n{\n"
                    "#if false\n"
                    "    private static readonly System.Type Probe = typeof(Avalonia.Controls.Button);\n"
                    "#endif\n"
                    '    private const string Name = "Avalonia";\n\n'
                    "    /* #define REVIEW\n"
                    "       #define OTHER */\n"
                    "    internal static string Value() => Name;\n"
                    "}\n",
                ),
                Put("src/Lv6.Remark/Presentation/ReviewTupleAlias.cs", "global using S = (string, int);\n"),
            ],
            must=[GATE_OK],
            must_not=["新增", "Traceback"],
        )
    )

    # ---- A15：扩大 §5 例外被拒。
    a15 += [
        Step(
            "未登记的新增符号",
            1,
            [append_editor_core_probe()],
            must=[
                "src/Lv6.Remark/Core/Editor/EditorCore.cs → Lv6.Remark.Hosting："
                f"例外文件里新增上层符号 {IMAGE_OPTIONS}，不在 ARCHITECTURE.md §5 该行的允许符号里"
            ],
        ),
        Step("写基线被拒", 1, [], ["--write-baseline"], must=[GATE_REFUSED]),
        Step("--force 仍被拒", 1, [], ["--write-baseline", "--force"], must=[GATE_REFUSED]),
    ]

    # ---- A16：§5 登记后可写基线；例外收缩。
    a16 += [
        write(
            ["--write-baseline"],
            [],
            verify=lambda work, out: expect_equal(
                targets_of(work, EDITOR_CORE), {"Lv6.Remark.Hosting": (True, {IMAGE_OPTIONS})}, "EditorCore.cs 的登记"
            ),
            label="§5 登记后写基线",
        ),
        Step(
            "删除例外 using 后检查",
            1,
            [Edit(EDITOR_CORE, "using Lv6.Remark.Hosting;\n", "")],
            must=[
                "[失效·reverse_dependencies] src/Lv6.Remark/Core/Editor/EditorCore.cs → Lv6.Remark.Hosting："
                "已登记的引用 using 已删除，需收缩基线",
                GATE_FAILED,
            ],
        ),
        write(["--write-baseline"], [], label="收缩写基线"),
        Step(
            "复核",
            0,
            [],
            must=[GATE_OK],
            verify=lambda work, out: expect_equal(
                targets_of(work, EDITOR_CORE), {"Lv6.Remark.Hosting": (False, {IMAGE_OPTIONS})}, "收缩后 EditorCore.cs 的登记"
            ),
        ),
    ]
    a16[0].changes += [
        append_editor_core_probe(),
        Edit(
            "ARCHITECTURE.md",
            EDITOR_CORE_ROW,
            "| 2 | `src/Lv6.Remark/Core/Editor/EditorCore.cs` | `Lv6.Remark.Hosting` | `using`、`"
            + IMAGE_OPTIONS
            + "` | 矩阵用例 A16：登记文件内对 `ImageEditorOptions` 的直接使用 |",
        ),
    ]

    # ---- A17：未分层文件只收不扩。
    a17 += [
        write(
            ["--write-baseline"],
            [],
            verify=lambda work, out: expect_equal(
                set(baseline_of(work)["unlayered_files"]),
                {"src/Lv6.Remark/Localization/Strings.Designer.cs", "src/Lv6.Remark/Properties/AssemblyInfo.cs"},
                "迁入后的未分层文件",
            ),
            label="迁入分层目录后写基线",
        ),
        Step(
            "新增未分层文件时 --force 被拒",
            1,
            [Put("src/Lv6.Remark/Helpers/ReviewHelper.cs", "namespace Lv6.Remark.Helpers;\n\ninternal static class ReviewHelper { }\n")],
            ["--write-baseline", "--force"],
            must=["新增未分层源文件 src/Lv6.Remark/Helpers/ReviewHelper.cs"],
        ),
        Step(
            "迁回原位后检查",
            1,
            [Delete("src/Lv6.Remark/Helpers/ReviewHelper.cs"), Move("src/Lv6.Remark/Core/Helpers/SkiaCompat.cs", SKIA_COMPAT)],
            must=["未分层文件 src/Lv6.Remark/Helpers/SkiaCompat.cs 已不在基线中"],
        ),
        Step("迁回原位后 --force 被拒", 1, [], ["--write-baseline", "--force"], must=["未分层文件 src/Lv6.Remark/Helpers/SkiaCompat.cs 已不在基线中"]),
    ]
    a17[0].changes.append(Move(SKIA_COMPAT, "src/Lv6.Remark/Core/Helpers/SkiaCompat.cs"))

    # ---- A18：泛型元数不同的同名 partial 按新类型另行登记。
    a18 += [
        Step(
            "新增跨层泛型 partial",
            1,
            [
                Put(
                    "src/Lv6.Remark/Core/Annotations/Shapes/ReviewArrowGeneric.cs",
                    "namespace Lv6.Remark.Core.Annotations;\n\n"
                    "public partial class ArrowAnnotation<T>\n{\n"
                    "    private T ReviewValue = default!;\n\n"
                    "    public T Review() => ReviewValue;\n"
                    "}\n",
                ),
                Put(
                    "src/Lv6.Remark/Presentation/Rendering/AnnotationVisuals/ReviewArrowGeneric.Visual.cs",
                    "namespace Lv6.Remark.Core.Annotations;\n\n"
                    "public partial class ArrowAnnotation<T>\n{\n"
                    "    public T ReviewValue2 { get; set; } = default!;\n"
                    "}\n",
                ),
            ],
            must=["T:Lv6.Remark.Core.Annotations.ArrowAnnotation`1：新增跨目录 partial（core + presentation；"],
        ),
        Step("写基线被拒", 1, [], ["--write-baseline"], must=[GATE_REFUSED]),
    ]

    generic = "T:Lv6.Remark.Core.Annotations.ArrowAnnotation`1"
    hosting_generic = "T:Lv6.Remark.Hosting.ReviewGeneric`1"
    a18 += [
        Step("双反引号登记泛型 partial 与泛型上层符号", 0, [
            Edit("ARCHITECTURE.md", "**未分层文件**", f"跨目录 partial：``{generic}``。\n\n**未分层文件**"),
            Edit("ARCHITECTURE.md", EDITOR_CORE_ROW, EDITOR_CORE_ROW.replace("| `using` |", f"| `using`、``{hosting_generic}`` |")),
            Put("src/Lv6.Remark/Hosting/ReviewGeneric.cs", "namespace Lv6.Remark.Hosting; internal class ReviewGeneric<T> {}"),
            Edit(EDITOR_CORE, EDITOR_CORE_BODY, EDITOR_CORE_BODY + "    private static System.Type ReviewGenericType() => typeof(ReviewGeneric<int>);\n"),
        ], ["--write-baseline"], must=[GATE_WRITTEN],
             verify=lambda work, out: expect_equal(symbols_of(work, EDITOR_CORE), {hosting_generic}, "登记的泛型符号")),
        Step("复核完整泛型 docid", 0, must=[GATE_OK]),
    ]

    for step in (a11[0], a15[0], a16[0], a18[2]):
        step.changes[:0] = editor_core_fixture()

    # ---- A19：工具工程被注入项目引用；工具工程被加进 sln。
    a19 += [
        Step(
            "工具工程加项目引用",
            1,
            [
                Edit(
                    TOOL_CSPROJ,
                    "\n</Project>",
                    item_group(
                        '<ProjectReference Include="../../src/Lv6.Remark.Tiff/Lv6.Remark.Tiff.csproj" ReferenceOutputAssembly="false" SkipGetTargetFrameworkProperties="true" />'
                    ),
                )
            ],
            must=["[硬规则·工具工程] Lv6.Remark.StaticAudit：不允许项目引用 ../../src/Lv6.Remark.Tiff/Lv6.Remark.Tiff.csproj"],
        ),
        Step(
            "工具工程加进 sln",
            1,
            [
                Restore(TOOL_CSPROJ),
                Command(["dotnet", "sln", "lv6-remark.sln", "add", TOOL_CSPROJ]),
            ],
            must=["[硬规则·工程登记]", "lv6-remark.sln"],
        ),
    ]

    a19.append(Step("工具目标在实际构建期加入 ProjectReference", 1, [
        Restore("lv6-remark.sln"),
        Edit(TOOL_CSPROJ, "</Project>", """<Target Name="ReviewProjectRef" BeforeTargets="AssignProjectConfiguration">
    <ItemGroup><ProjectReference Include="../../src/Lv6.Remark.Tiff/Lv6.Remark.Tiff.csproj" ReferenceOutputAssembly="false" SkipGetTargetFrameworkProperties="true" /></ItemGroup>
  </Target>
</Project>"""),
        Command([sys.executable, "-c", "import json,subprocess,sys; assert not json.loads(subprocess.check_output("
                 "['dotnet','msbuild',sys.argv[1],'-getItem:ProjectReference','-nologo']))['Items']['ProjectReference']", TOOL_CSPROJ]),
    ], must=["Lv6.Remark.StaticAudit：不允许项目引用 ../../src/Lv6.Remark.Tiff/Lv6.Remark.Tiff.csproj"]))

    # ---- A20：分析器防篡改，失败关闭。
    a20 += [
        Step(
            "卸载分析器",
            2,
            [
                Edit(
                    PROPS,
                    "</Project>",
                    "  <Target Name=\"ReviewStripAnalyzer\" AfterTargets=\"_Lv6AuditMount\"><ItemGroup><Analyzer Remove=\"$(Lv6AuditAssemblyFile)\" /></ItemGroup></Target>\n</Project>",
                )
            ],
            must=["SARIF 心跳 LV6A000 出现 0 条"],
        ),
        Step(
            "#pragma 禁用 LV6B001",
            1,
            [
                Restore(PROPS),
                Put(
                    "src/Lv6.Remark/Core/ReviewPragma.cs",
                    "#pragma warning disable LV6B001\n"
                    "namespace Lv6.Remark.Core;\n\n"
                    "internal static class ReviewPragma\n{\n"
                    "    internal static System.Type Probe() => typeof(Avalonia.Controls.Button);\n"
                    "}\n",
                ),
            ],
            must=["src/Lv6.Remark/Core/ReviewPragma.cs:1：禁止源码级抑制 pragma LV6B001", "新增反向引用（T:Avalonia.Controls.Button）"],
        ),
        Step(
            ".editorconfig 把 LV6B001 设为 none",
            1,
            [
                Delete("src/Lv6.Remark/Core/ReviewPragma.cs"),
                Put(".editorconfig", lambda old: old + "\n[*.cs]\ndotnet_diagnostic.LV6B001.severity = none\n"),
            ],
            must=["禁止在分析器配置文件里覆写 LV6* 规则", "LV6B001 的编译期级别在"],
        ),
    ]

    a20.extend(suppression_attribute_steps())
    a20.extend(evidence_integrity_steps())

    # ---- A21：基线缺失与损坏。
    a21 += [
        Step("基线缺失", 2, [Delete(BASELINE)], must=["边界基线缺失"]),
        Step("基线不是合法 JSON", 2, [Put(BASELINE, "{\n")], must=["不是合法 JSON"]),
        Step("--force 从零重建", 0, [], ["--write-baseline", "--force"], must=[GATE_WRITTEN]),
        Step("重建后复核", 0, [], must=[GATE_OK]),
        Step(
            "嵌套字段类型错误",
            2,
            [Put(BASELINE, lambda old: broken_baseline(old, lambda data: data.__setitem__("reverse_dependencies", "x")))],
            must=["reverse_dependencies"], verify=missing_policy_control,
        ),
        Step(
            "references 项缺必填键",
            2,
            [Restore(BASELINE), Put(BASELINE, lambda old: broken_baseline(old, drop_reference_key))],
            must=["references"],
        ),
    ]

    a21.append(Step("基线版本是浮点数", 2, [
        Restore(BASELINE), Put(BASELINE, lambda old: broken_baseline(old, lambda data: data.update(version=float(data["version"])))),
    ], must=["版本"]))
    a21.append(Step("旧基线浮点版本 4.0", 2, [Put(BASELINE, lambda old: broken_baseline(old, lambda data: data.update(version=4.0)))],
                    must=["版本"]))
    a21.extend(suppression_admission_steps())

    # ---- A22：超时与门禁脚本缺失。
    a22 += [
        Step(
            "dotnet 超时",
            2,
            [
                Put("shim/dotnet", "#!/bin/sh\nsleep 600\n"),
                Command(["chmod", "+x", "shim/dotnet"]),
            ],
            ["--dotnet", "shim/dotnet"],
            env={"LV6_STATIC_GATE_TIMEOUT": "2"},
            must=["超时"],
        ),
        Step(
            "check.sh --fast 时脚本缺失",
            1,
            [Delete(GATE)],
            ["--fast"],
            script=CHECK,
            must=["缺少静态检查脚本"],
        ),
        Step(
            "脚本异常退出码透传",
            23,
            [Put(GATE, "import sys\n\nsys.exit(23)\n")],
            ["--fast"],
            script=CHECK,
            must_not=[CHECK_OK],
        ),
    ]

    a22.extend(build_failure_steps())

    # ---- A1：交付程序本身（真实工作区）。
    for round_no in range(1, 4):
        real.append(Step(f"真实工作区 --fast 第 {round_no} 轮", 0, [], ["--fast"], script=CHECK, must=[CHECK_OK], must_not=["Traceback"]))
    real.append(Step("真实工作区 --verify-package", 0, [], ["--verify-package"], script=CHECK, must=[CHECK_OK], must_not=["Traceback"]))

    for step in real:
        bundle = "full" if "--verify-package" in step.argv else "fast"
        step.verify = lambda work, _, b=bundle: verify_standard_configs(work, work / "artifacts/check" / b / "audit")
    return [
        Case("a01", "A1 干净门禁三轮 + 出包核对（真实工作区）", real, real_workspace=True),
        Case("a02", "A2 直接／目标期注入 ProjectReference", a02),
        Case("a03", "A3 传递项目引用注入", a03),
        Case("a04", "A4 禁止的包引用", a04),
        Case("a05", "A5 FrameworkReference 与显式 Reference", a05),
        Case("a06", "A6 MSBuild Using 与非法 InternalsVisibleTo", a06),
        Case("a07", "A7 未登记工程与仓根 Directory.Build.targets", a07),
        Case("a08", "A8 响应文件", a08),
        Case("a09", "A9 DefineConstants 含逗号与空格", a09),
        Case("a10", "A10 直接与链式语义引用", a10),
        Case("a11", "A11 隐式绑定", a11),
        Case("a12", "A12 global using 全部形式", a12),
        Case("a13", "A13 本地构造别名与 .g.cs", a13),
        Case("a14", "A14 被禁用分支与无害构造", a14),
        Case("a15", "A15 扩大 §5 例外被拒", a15),
        Case("a16", "A16 §5 登记与例外收缩", a16),
        Case("a17", "A17 未分层文件只收不扩", a17),
        Case("a18", "A18 泛型元数不同的同名 partial", a18),
        Case("a19", "A19 工具工程的引用与 sln 归属", a19),
        Case("a20", "A20 分析器防篡改", a20),
        Case("a21", "A21 基线缺失与损坏", a21),
        Case("a22", "A22 超时与门禁脚本缺失", a22),
        Case("a23", "A23 源码抑制身份与作用范围", suppression_identity_steps()),
        Case("a24", "A24 partial 方法的声明与实现范围", partial_method_scope_steps()),
        Case("a25", "A25 全局分析器配置优先级与真实诊断", global_config_priority_steps()),
    ] + configuration_cases()


# ---------------------------------------------------------------- B 组诊断基线


DIAG = "tools/check_diagnostics.py"
DIAG_BASELINE = "build/diagnostics-baseline.json"


def diagnostic_cases():
    """B23–B45。每次变更只发生在当前用例的仓库副本中。"""
    probe = "src/Lv6.Remark/Core/ReviewDiagnostic.cs"
    # 夹具按 C# 的默认排版书写（类型的花括号独占一行、成员缩进 4 格）：运行 build/check.sh 的步骤会先过空白格式校验，
    # 排版不合规的源文件会先被格式校验拦下，走不到这里要验证的诊断步骤。
    unit = "namespace Lv6.Remark.Core;\n\ninternal static class ReviewDiagnostic\n{\n%s\n}\n"
    clean = "internal static string Show(int value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);"
    warn = clean.replace("System.Globalization.CultureInfo.InvariantCulture", "")
    audit = "artifacts/diag-evidence"
    offline = ["--audit-dir", audit]
    record = ["--write-baseline", "--force", "--note", "D129: 录制隔离夹具"]
    editor = ".editorconfig"
    no_decision = ["--write-baseline", "--force", "--note", "D98765: 隔离夹具"]

    def step(label, code, changes=(), argv=(), must=(), **kwargs):
        return Step(label, code, list(changes), list(argv), script=DIAG, must=list(must), **kwargs)

    def text(body, prefix=""):
        # 预处理指令必须顶格（格式化器要求 # 在第 1 列），其余成员缩进 4 格。
        indented = "\n".join(part if part.lstrip().startswith("#") else textwrap.indent(part, "    ")
                             for part in body.split("\n"))
        return prefix + unit % indented

    def source(body, prefix=""):
        return Put(probe, text(body, prefix))

    def config(key, pattern="*.cs"):
        return [Restore(editor), Put(editor, lambda old: old + f"\n[{pattern}]\n{key}\n")]

    def save_audit(work, output):
        match = re.search(r"审计目录保留：(.+)", output)
        if not match:
            return ["缺少 --keep-audit 的归档路径"]
        retained = Path(match[1].strip())
        shutil.copytree(retained, work / audit)
        return []

    def swaps(label, before, after, rule="CA1305"):
        return [step("录制" + label, 0, [source(before)], record, [GATE_WRITTEN]),
                step(label + "换位", 1, [source(after)], must=[rule, "新增", "失效"])]

    twin = """internal static string Format(bool a) {
        if (a) { int value = 42; return value.ToString(); }
        else { string value = "42"; return value.ToString(); }
    }"""
    ic = "System.Globalization.CultureInfo.InvariantCulture"
    call = "x.ToString()"
    good = f"x.ToString({ic})"
    left = "internal static string F(int x, int y) => x.ToString() + y.ToString(" + ic + ");"
    right = "internal static string F(int x, int y) => x.ToString(" + ic + ") + y.ToString();"
    lambda_body = "static string F(int x) { System.Func<string> a = () => %s; System.Func<string> b = () => %s; return a() + b(); }"
    ordinary = "static void F(int x) { System.GC.KeepAlive(%s); System.GC.KeepAlive(%s); }"
    ctor = """internal sealed class C {
        [System.Obsolete("use int")] internal C() { }
        internal C(int x) { }
    }
    internal static void Make() { _ = new %s; _ = new %s; }"""
    branch = "internal static string F(bool a, int x) { if (a) return string.Empty; else return %s; }" % call
    b28 = [step("登记无花括号的 else", 0, [source(branch)], record),
           step("只往 then 增加同名合规调用", 0, [source(branch.replace("return string.Empty;", f"return {good};"))]),
           step("空行、注释、折行与缩进", 0, [source("\n" * 45 + branch.replace(call, "x /* 参数 */\n   .ToString(\n   )"))])]
    b29 = []
    for label, body, prefix in [
        ("pragma", "#pragma warning disable CA1305\n" + warn + "\n#pragma warning restore CA1305", ""),
        ("SuppressMessage 别名", '[S("Globalization","CA1305")]\n' + warn,
         "using S = System.Diagnostics.CodeAnalysis.SuppressMessageAttribute;\n"),
        ("nullable", "#nullable disable warnings\n" + clean + "\n#nullable restore warnings", ""),
        ("line", '#line 900 "virtual.cs"\n' + warn + "\n#line default", ""),
        ("line hidden", "#line hidden\n" + warn + "\n#line default", ""),
        ("生成文件头", clean, "// <auto-generated/>\n"),
    ]:
        b29.append(step(label, 1, [source(body, prefix)], must=["源码抑制"]))
    for i, original in enumerate(partial_method_scope_steps()):
        changes = list(original.changes)
        if i == 0:
            changes.insert(0, Delete(probe))
        b29.append(Step(original.label, original.expect, changes, original.argv, script=DIAG, must=original.must))


    partial_source = "src/Lv6.Remark/Core/ReviewR6Scope.cs"
    attr = "[ReviewLegacy] "
    definition = "static partial void Print();"
    implementation = "static partial void Print() { }"
    parts = ("namespace Lv6.Remark.Core;\n[System.Obsolete(\"fixture\")] "
             "internal sealed class ReviewLegacyAttribute : System.Attribute { }\n"
             "internal partial class ReviewPart {\n%s\n%s\n}\n")

    def bound_role(expected):
        def verify(work, output):
            kept = Path(re.search(r"审计目录保留：(.+)", output)[1])
            sites = json.loads((kept / "fingerprints.json").read_bytes())["sites"]
            roles = [row["member"] for row in sites if row["file"] == partial_source
                     and "ReviewLegacy" in row["tokens"] and "ReviewPart.Print" in row["member"]]
            return expect_equal(any(value.endswith(expected) for value in roles), True, "真实诊断的 partial 部件")
        return verify

    b29 += [step("登记声明部件上的过时特性调用", 0,
                 [Put(partial_source, parts % (attr + definition, implementation))],
                 [*record, "--keep-audit"], verify=bound_role("/definition")),
            step("只将告警从声明部件移到实现", 1,
                 [Put(partial_source, parts % (definition, attr + implementation))],
                 ["--keep-audit"], ["CS0618", "新增", "失效"], verify=bound_role("/implementation"))]

    b31 = [step(key, 1, config(key), must=["抑制配置"]) for key in
           ("dotnet_diagnostic.CA1305.severity = none # review", "dotnet_diagnostic.CA1305.severity = silent")]
    # 限定到真实报告 CA1305 的探针，工具自身的 nullable 声明仍按严格构建。
    b31.append(step("将探针标为生成代码", 1, [source(warn), *config("generated_code = true", "ReviewDiagnostic.cs")],
                    must=["抑制配置", "editorconfig_generated_code", probe]))
    extra = "src/Lv6.Remark/.globalconfig"
    b31.append(step("新增手写全局配置", 1, [Delete(probe), Restore(editor), Put(extra, "is_global=true\ndotnet_diagnostic.CA1305.severity=none\n")], must=[extra]))
    priorities = global_config_priority_steps()
    # A25 使用严格语境的离线证据；诊断入口需要 Recommended 证据，且写入必须在线。
    # 两轮仍核验相同源码哈希、Csc 实参与真实 CA1305 级别。
    priorities[1].changes[-2:] = [Command(["cp", DIAG_BASELINE, "artifacts/diagnostics.before"])]
    priorities[1].argv = ["--keep-audit"]
    pair = ["src/Lv6.Remark/review-a.globalconfig", "src/Lv6.Remark/review-b.globalconfig"]
    def verify_swapped_evidence(work, output):
        audit = Path(re.search(r"审计目录保留：(.+)", output)[1])
        return probe_evidence(work, audit, [], pair)
    priorities[1].verify = verify_swapped_evidence
    priorities[2].argv = ["--write-baseline"]
    priorities[3].argv = ["--write-baseline", "--force"]
    priorities[4].argv = list(APPROVED_WRITE)
    def verify_diagnostic_swap(work, _):
        from static_gate_common import config_projection_hash
        before = json.loads((work / "artifacts/diagnostics.before").read_bytes())
        after = json.loads((work / DIAG_BASELINE).read_bytes())
        expected = copy.deepcopy(before)
        for path, level in zip(pair, (100, 200)):
            expected["analyzer_configs"][path]["global_config"].update(global_level=str(level), effective_level=level)
            record = expected["analyzer_configs"][path]
            record["sha256"] = config_projection_hash(record)
        refs = expected["diagnostic_policy"][MAIN_POLICY]["configs"]
        a, b = refs.index(pair[0]), refs.index(pair[1])
        refs[a], refs[b] = refs[b], refs[a]
        expected["notes"] = [row for row in expected["notes"] if not (row["project"] == "Lv6.Remark" and row["rule"] == "CA1305")]
        overrides = expected["rule_overrides"]["Lv6.Remark"]
        overrides.remove("CA1305=note")
        overrides.append("CA1305=disabled:default")
        overrides.sort()
        expected["source"] = after["source"]
        return [f"批准后出现夹具以外的差异：{key}" for key in expected.keys() | after.keys() if expected.get(key) != after.get(key)]
    priorities[4].verify = verify_diagnostic_swap
    for original in priorities:
        verify = original.verify
        if original.label == "普通写入保留原始优先级拼写":
            def verify(work, _):
                saved = json.loads((work / DIAG_BASELINE).read_bytes())
                # 查目标配置本身的原始拼写及生效工程；共用读取接口可调整登记表的层级。
                path = "src/Lv6.Remark/review-a.globalconfig"
                def contains_record(value):
                    if isinstance(value, list):
                        return any(map(contains_record, value))
                    if not isinstance(value, dict):
                        return False
                    if path in value:
                        record = json.dumps(value[path])
                        return '"+0100"' in record and '"Lv6.Remark"' in record
                    return any(map(contains_record, value.values()))
                return expect_equal(contains_record(saved), True, "目标配置的原始优先级与生效工程")
        b31.append(Step(original.label, original.expect, list(original.changes), original.argv, script=DIAG,
                        must=original.must, verify=verify))
    b31[-len(priorities)].changes.insert(0, Delete(extra))

    snapshot = "original-diagnostic-baseline.json"
    copy_original = Command(["cp", DIAG_BASELINE, snapshot])
    def unchanged(work, _):
        return expect_equal((work / DIAG_BASELINE).read_bytes() == (work / snapshot).read_bytes(), True, "拒写后基线原字节")
    b33 = []
    for label, changes in [("源码抑制", [source("#pragma warning disable CA1305\n" + warn)]),
                           ("配置严重级别", config("dotnet_diagnostic.CA1305.severity = none"))]:
        b33 += [step(label + "检查", 1, changes + [copy_original], must=["抑制"]),
                step("普通写入", 1, argv=["--write-baseline"], must=[GATE_REFUSED], verify=unchanged),
                step("决策未登记", 1, argv=no_decision, must=[GATE_REFUSED], verify=unchanged),
                step("登记决策后强写", 0, [Put("DECISIONS.md", lambda s: s + "\n## D98765 矩阵临时决策\n")], no_decision),
                step("复核", 0)]
        if label == "源码抑制":
            b33[-1].changes += [Restore("DECISIONS.md")]
    b33 += [step("禁止批准 LV6 抑制", 1, [source("#pragma warning disable LV6B001\n"+warn), copy_original],
                 record, ["硬规则"], verify=unchanged)]

    def set_prop(rel, name, value):
        return Put(rel, lambda s: s.replace("</Project>", f"<PropertyGroup><{name}>{value}</{name}></PropertyGroup>\n</Project>"))

    b34 = [step("工程 NoWarn", 1, [set_prop(MAIN_CSPROJ, "NoWarn", "$(NoWarn);CA1305")], must=["NoWarn"]),
           step("props 禁用分析器", 1, [Restore(MAIN_CSPROJ), set_prop(PROPS, "RunAnalyzersDuringBuild", "false")], must=["RunAnalyzers"]),
           step("目标执行期 AnalysisMode=None", 1, [Restore(PROPS), Put(MAIN_CSPROJ, lambda s: s.replace("</Project>",
                '<Target Name="ReviewMode" BeforeTargets="CoreCompile"><PropertyGroup><AnalysisMode>None</AnalysisMode></PropertyGroup></Target>\n</Project>'))],
                must=["AnalysisMode"]),
           step("响应文件", 1, [Restore(MAIN_CSPROJ), Put("review.rsp", "/nowarn:CA1305\n")], must=["review.rsp"])]
    response = "$(MSBuildProjectDirectory)/../../artifacts/review.args"
    b34 += [step("Csc 单层响应参数", 1, [Delete("review.rsp"), Put("artifacts/review.args", "/nowarn:CA1305\n"),
                set_prop(MAIN_CSPROJ, "CompilerResponseFile", response)], must=["CompilerResponseFile"]),
            step("Csc 嵌套响应参数", 1, [Put("artifacts/inner.args", "/nowarn:CA1305\n"),
                Put("artifacts/review.args", "@../../artifacts/inner.args\n")], must=["CompilerResponseFile"])]
    err = "src/Lv6.Remark/Core/ReviewError.cs"
    shim = "shim/dotnet"
    def executable(text):
        return [Put(shim, text), Command(["chmod", "+x", shim])]
    failures = [step("CS0103", 1, [Put(err, "class ReviewError { int F() => Missing; }")], must=["error CS0103"]),
                step("真实 CA1305 error", 1, [Put(err, text(warn))] + config("dotnet_diagnostic.CA1305.severity = error"), must=["error CA1305"]),
                step("MSB4184", 2, [Delete(err), Restore(editor), set_prop(MAIN_CSPROJ, "ReviewBad", "$([System.Int32]::Parse('no'))")], must=["MSB4184"])]

    sarif = audit + "/Lv6.Remark.net10.0.sarif"
    keep = step("封存干净证据", 0, argv=["--keep-audit"], verify=save_audit)
    def without_heartbeat(old):
        data = json.loads(old)
        rows = data["runs"][0]["results"]
        rows[:] = [r for r in rows if r["ruleId"] != "LV6A000"]
        return json.dumps(data)
    b38 = [keep, step("缺 SARIF", 2, [Move(sarif, sarif+".original")], offline, ["SARIF"]),
           step("坏 SARIF", 2, [Put(sarif, "{")], offline, ["SARIF"]),
           step("缺心跳", 2, [Command(["cp", sarif+".original", sarif]), Put(sarif, without_heartbeat)], offline, ["心跳"]),
           step("目标移走分析器", 2, [Put(MAIN_CSPROJ, lambda s: s.replace("</Project>",
                '<Target Name="ReviewRemove" AfterTargets="_Lv6AuditMount"><ItemGroup><Analyzer Remove="$(Lv6AuditAssemblyFile)"/></ItemGroup></Target></Project>'))],
                must=["心跳"]),
           step("无错误行返回 17", 2, [Restore(MAIN_CSPROJ), *executable('#!/bin/sh\ncase "$1" in build) exit 17;; *) exec dotnet "$@";; esac\n')],
                ["--dotnet", shim], ["17"])]
    reseal_old = """import hashlib, json, sys
from pathlib import Path
path = Path(sys.argv[1])
receipt = json.loads(path.read_bytes())
receipt['version'] -= 1
path.write_text(json.dumps(receipt))
meta = path.parent / 'build.json'
data = json.loads(meta.read_bytes())
data['receipt_sha256'][path.name] = hashlib.sha256(path.read_bytes()).hexdigest()
meta.write_text(json.dumps(data))
"""
    b38[-1].changes.append(Command(["cp", sarif + ".original", sarif]))
    previous = []
    for project, tfm in (("Lv6.Remark", "net10.0"), ("Lv6.Remark.StaticAudit", "netstandard2.0")):
        receipt = f"{audit}/{project}.{tfm}.receipt.json"
        meta = audit + "/build.json"
        b38.append(step(f"{project} 旧回执即使摘要匹配仍拒绝", 2, [
            *previous, Command(["cp", meta, meta + ".original"]), Command(["cp", receipt, receipt + ".original"]),
            Command([sys.executable, "-c", reseal_old, receipt])], offline, ["版本不是", project]))
        previous = [Command(["cp", receipt + ".original", receipt]), Command(["cp", meta + ".original", meta])]
    b39 = []
    for label, mutation in [
        ("嵌套 null", lambda d: d["diagnostics"].__setitem__(0, None)),
        ("布尔冒充整数", lambda d: d["notes"][0].update(line=True)),
        ("错误容器", lambda d: d.update(rule_overrides=[])),
        ("缺必填键", lambda d: d["diagnostics"][0].pop("member")),
    ]:
        b39.append(step(label, 2, [Restore(DIAG_BASELINE), Put(DIAG_BASELINE, lambda s, m=mutation: broken_baseline(s, m))], must=["基线"]))
    for bad in ("{", "null"):
        b39 += [step("损坏基线检查", 2, [Put(DIAG_BASELINE, bad)], must=["基线"]),
                step("显式恢复", 0, argv=record), step("恢复后复核", 0)]

    b39.append(step("损坏基线与新受管配置拒绝恢复", 1,
                    [*config("dotnet_diagnostic.CA1305.severity = none"), Put(DIAG_BASELINE, "{"), copy_original],
                    ["--write-baseline", "--force"], ["抑制准入"], verify=unchanged))

    restore_calls = "artifacts/restores.txt"
    counter = '#!/bin/sh\nif [ "$1" = restore ]; then echo restore >> ' + restore_calls + '; fi\nexec dotnet "$@"\n'
    def count_restores(number):
        return lambda work, _: expect_equal(len((work / restore_calls).read_text().splitlines()), number, "显式还原次数")
    replay = """#!/bin/sh
case "$*" in
  *'build lv6-remark.sln'*)
    for arg do case "$arg" in -p:Lv6AuditDir=*) out=${arg#*=};; esac; done
    cp -a artifacts/diag-evidence/. "$out/"
    cat artifacts/diag-evidence/build.txt
    exit 0;;
esac
exec dotnet "$@"
"""
    details = "src/Lv6.Remark/Presentation/Views/BrowserWindowDetailsRow.cs"
    generator_input = """using CommunityToolkit.Mvvm.ComponentModel;
namespace Lv6.Remark.Presentation;
internal partial class ReviewGenerated : ObservableObject
{
    [ObservableProperty] private int count;
}
"""

    def without_specific_option(old):
        data = json.loads(old)
        options = data["effective_options"]["Lv6.Remark"]["specific"]
        del options[sorted(options)[0]]
        return json.dumps(data)

    def mapped_calls(integer_method):
        getters = [f"private static int Get{m}() => 42;" if m == integer_method
                   else f'private static string Get{m}() => "42";' for m in "AB"]
        calls = [f"""internal static string {m}() {{
var x = Get{m}();
#line 900 "virtual.cs"
return x.ToString();
#line default
}}""" for m in "AB"]
        return source("\n".join(getters + calls))

    def mapped_positions(work, output):
        kept = Path(re.search(r"审计目录保留：(.+)", output)[1])
        sites = json.loads((kept / "fingerprints.json").read_bytes())["sites"]
        positions = [(s["index"], s["line"], s["column"]) for s in sites if s["file"] == probe]
        indices = {i for i, _, _ in positions}
        # 期望值取自夹具原文：每处 `return x.ToString();` 里接收者 x 的真实行列，不写死数字。
        lines = (work / probe).read_text(encoding="utf-8").split("\n")
        expected = sorted((number, line.index("x.ToString()") + 1)
                          for number, line in enumerate(lines, 1) if "return x.ToString();" in line)
        return (expect_equal(len(indices), 1, "同一 SARIF 诊断") + expect_equal(len(expected), 2, "夹具里的告警位置") +
                expect_equal(sorted((l, c) for _, l, c in positions), expected, "重复映射的物理位置"))

    def legacy_diagnostics(text):
        data = json.loads(text)
        data["version"] = 5
        del data["diagnostic_policy"]
        data["analyzer_configs"] = {".editorconfig": {
            "sha256": hashlib.sha256((ROOT / editor).read_bytes()).hexdigest(), "settings": []}}
        return json.dumps(data)

    force = ["--write-baseline", "--force"]
    register_v5 = Command(["git", "-c", "user.name=matrix", "-c", "user.email=matrix@example.invalid",
                           "-c", "commit.gpgsign=false", "commit", "-qm", "register v5", "--", DIAG_BASELINE])
    corrupt = [Put(DIAG_BASELINE, "{"), copy_original]

    return [
        Case("b23", "干净、离线复核与离线拒写", [keep, step("离线只读", 0, argv=offline),
             step("离线写入", 2, argv=offline+["--write-baseline"], must=["离线"])]),
        Case("b24", "新告警与显式收缩", [step("新增 CA1305", 1, [source(warn)], must=["新增", "CA1305"]),
             step("修掉一条存量", 1, [Delete(probe), Edit(details, "annotations.Value.ToString()", f"annotations.Value.ToString({ic})")], must=["失效", "CA1305"]),
             step("收缩", 0, argv=["--write-baseline"]), step("复核", 0)]),
        Case("b25", "if/else 双生调用", swaps("分支", twin, twin.replace("int value = 42", "SWAP").replace('string value = "42"', "int value = 42").replace("SWAP", 'string value = "42"'))),
        Case("b26", "表达式体与匿名函数", swaps("表达式体", left, right) + swaps("lambda", lambda_body%(call,good), lambda_body%(good,call))),
        Case("b27", "同块方法及普通/全限定构造重载", swaps("同块", ordinary%(call,good), ordinary%(good,call)) +
             swaps("普通构造", ctor%("C()", "C(1)"), ctor%("C(1)", "C()"), "CS0618") +
             swaps("全限定构造", ctor%("C()", "global::Lv6.Remark.Core.ReviewDiagnostic.C(1)"),
                   ctor%("global::Lv6.Remark.Core.ReviewDiagnostic.C(1)", "C()"), "CS0618")),
        Case("b28", "跨分支合规调用与纯排版", b28),
        Case("b29", "源码抑制和 partial 部件", b29),
        Case("b30", "普通文件与 .g.cs", [step("普通文件", 1, [source(warn)], must=["CA1305"]),
             step("改名用户文件", 1, [Move(probe, probe[:-3]+".g.cs")], must=[".g.cs", "generated_filename"]),
             step("生成器虚拟树上的实际抑制", 1, [Delete(probe[:-3]+".g.cs"),
                  Put("src/Lv6.Remark/Presentation/ReviewGenerated.cs", generator_input)],
                  must=["ReviewGenerated.g.cs", "sarif_suppressed CS0618"])]),
        Case("b31", "手写配置与实测全局优先级", b31),
        Case("b32", "root 与排版项", [step("root", 1, [Edit(editor, "root = true", "root = false")], must=[editor]),
             step("空行注释排版项", 0, config("# review\nindent_size = 2"))]),
        Case("b33", "抑制写入准入与原字节", b33),
        Case("b34", "编译硬约束与响应文件", b34),
        Case("b35", "XML 注释", [step("未生效的 NoWarn", 0, [Put(PROPS, lambda s: s.replace("</Project>","<!-- <NoWarn>CA1305</NoWarn> -->\n</Project>"))])]),
        Case("b36", "源码错误与基础设施错误", failures),
        Case("b37", "新请求收到整套旧证据", [keep, step("重放旧日志、回执与 SARIF", 2, executable(replay), ["--dotnet", shim], ["令牌"])]),
        Case("b38", "缺坏证据与无错误行", b38),
        Case("b39", "递归 schema 与损坏恢复", b39),
        Case("b40", "SDK 元信息与还原次数", [step("仅 SDK 元信息不同", 0,
             [Put(DIAG_BASELINE, lambda s: broken_baseline(s, lambda d: d["source"].update(sdk_version="fixture")))],
             ["--keep-audit"], ["SDK"], verify=save_audit),
             step("损坏 assets", 0, [Put("artifacts/recommended/obj/Lv6.Remark/project.assets.json","{"), Put(restore_calls,""), *executable(counter)], ["--dotnet",shim], verify=count_restores(1)),
             step("只 touch 输入", 0, [Put(restore_calls,""), Command(["touch", PROPS])], ["--dotnet",shim], verify=count_restores(0)),
             step("登记漏了一条实际编译器选项", 1, [Restore(DIAG_BASELINE), Put(DIAG_BASELINE, without_specific_option)],
                  offline, ["实际编译器选项", "变化"])]),
        Case("b41", "短超时与快检缺诊断脚本", [step("短超时", 2, executable("#!/bin/sh\nsleep 10\n"), ["--dotnet",shim],
             ["超时"], env={"LV6_STATIC_GATE_TIMEOUT":"1"}),
             Step("隔离快检缺诊断入口", 1, [Delete(DIAG)], ["--fast"], script=CHECK, env={"LV6_CHECK_RECOMMENDED": "1"}, must=["缺少静态检查脚本 tools/check_diagnostics.py"])]),
        Case("b42", "组合门禁同时出现源码抑制与未登记包", [
             step("诊断侧见 #line hidden", 1, [source("#line hidden\n"+warn)], must=["源码抑制"]),
             Step("隔离快检同时有未登记包", 1, [Edit(TIFF_CSPROJ, "</Project>", item_group('<PackageReference Include="SkiaSharp" />'))],
                  ["--fast"], script=CHECK, must=["SkiaSharp", "源码抑制", "# line hidden"], must_not=[CHECK_OK])]),
        Case("b43", "同文件重复 #line 映射拒绝跨方法换位", [
            step("A 告警拒写", 2, [mapped_calls("A"), copy_original], [*record, "--keep-audit"],
                 ["歧义"], verify=lambda w, o: unchanged(w, o) + mapped_positions(w, o)),
            step("换为 B 告警仍拒绝", 2, [mapped_calls("B")], ["--keep-audit"], ["歧义"], verify=mapped_positions)]),
        Case("b44", "损坏基线从 HEAD v5 恢复须重新批准迁移", [
            step("正常 v5 缺原因", 2, [Put(DIAG_BASELINE, legacy_diagnostics), register_v5, copy_original],
                 force, ["v5 迁移", "D130"], verify=unchanged),
            step("损坏后历史原因无效", 2, corrupt, force, ["v5 迁移", "D130"], verify=unchanged),
            step("其他决策不能批准迁移", 2, argv=record, must=["v5 迁移", "D130"], verify=unchanged),
            step("本轮 D130 批准迁移", 0, argv=[*force, "--note", "D130: 恢复隔离夹具"], must=[GATE_WRITTEN]),
            step("复核迁移结果", 0)]),
        Case("b45", "损坏基线从 HEAD v6 恢复无需迁移", [
            step("无受管变化可恢复", 0, corrupt, force, [GATE_WRITTEN]),
            step("复核恢复结果", 0)]),
    ]


# ---------------------------------------------------------------- C 组空白格式门禁


FORMAT = "tools/check_format.py"
FORMAT_PROBE = "src/Lv6.Remark/Core/Abstractions/IAnnotationToolbarAdapter.cs"
FORMAT_EVIDENCE = "artifacts/format/dotnet-format.txt"
FORMAT_COMPLETE = "Format complete"
FORMAT_LOADED = "报告了配置来源的工程：Lv6.Remark, Lv6.Remark.App, Lv6.Remark.Tests, Lv6.Remark.Tiff"
TIFF_TESTS_CSPROJ = "tests/Lv6.Remark.Tiff.Tests/Lv6.Remark.Tiff.Tests.csproj"
RELEASE_PROBE = "tests/Lv6.Remark.Tiff.Tests/ReleaseOnlyFormatProbe.cs"
FAKE_DOTNET = "fake-dotnet/dotnet"
FORMAT_PROBE_HEAD = "#region License Information (GPL v3)\n"
# 被 .gitignore 忽略的中间产物：不进临时副本，校验前后内容不变。
STALE_EDITORCONFIG = "src/Lv6.Remark.App/obj/x64/Release/net10.0/Lv6.Remark.App.GeneratedMSBuildEditorConfig.editorconfig"

# C53：覆盖核对只认格式化器输出里的记录，所以用合成输出逐条验证它的判断，不依赖格式化器恰好在某个场景写出什么。
FORMAT_COVERAGE_SELFTEST = r'''
import sys
from pathlib import Path
sys.path.insert(0, "tools")
import check_format as format
import static_gate_common as gate

root = Path.cwd()
facts = {"Lv6.Remark": 195, "Lv6.Remark.App": 9, "Lv6.Remark.Tiff": 9, "Lv6.Remark.Tiff.Tests": 7, "Lv6.Remark.Tests": 68}
names = list(facts)


def log(projects, total=309, root_config=True, config_dir="obj/x64/Release"):
    lines = [f"Formatting code files in workspace '{root}'."]
    for name in projects:
        if root_config:
            lines.append(f"Project {name} is using configuration from '{root}/.editorconfig'.")
        lines.append(f"Project {name} is using configuration from '{root}/src/{name}/{config_dir}/"
                     f"net10.0/{name}.GeneratedMSBuildEditorConfig.editorconfig'.")
        lines.append("Project " + name + " is using configuration from '/usr/share/dotnet/sdk/11.0.100/Sdks/"
                     "Microsoft.NET.Sdk/analyzers/build/config/analysislevel_10_default.globalconfig'.")
    if total is not None:
        lines.append(f"Formatted {total} of {total} files.")
    return "\n".join(lines) + "\n"


def rejects(text, fragment, label):
    try:
        format.check_coverage(root, text, facts)
    except gate.GateError as error:
        assert fragment in str(error), (label, str(error))
        return
    raise AssertionError(label + "：没有拒绝")


summary = format.check_coverage(root, log(names), facts)
assert "5 个工程按 Release x64 装载" in summary and "受检 309 个文件" in summary and "288 个" in summary, summary
rejects(log(names[1:]), "未装载 " + names[0], "少一个工程")
rejects(log(names + ["Lv6.Remark.Extra"]), "多出 Lv6.Remark.Extra", "多出一个工程")
rejects(log([name for name in names if name != "Lv6.Remark.Tests"]), "未装载 Lv6.Remark.Tests", "名字互为前缀")
assert "5 个工程" in format.check_coverage(root, log(names + names[:1]), facts)  # 同一工程重复报告：按工程身份去重
assert "受检 288 个文件" in format.check_coverage(root, log(names, total=288), facts)  # 等于编译项总数：够
rejects(log(names, root_config=False), "没有绑定仓库根目录的 .editorconfig", "缺根配置")
rejects(log(names, config_dir="obj/Debug"), "以外的配置装载", "Debug 中间产物")
rejects(log(names, config_dir="obj/x64/Debug"), "以外的配置装载", "x64 Debug 中间产物")
rejects(log(names, total=287), "只核对了 287 个文件，少于解决方案 Release x64 编译项的总数 288 个", "受检数不足")
rejects(log(names, total=None), "没有受检文件数记录", "缺文件数记录")
rejects("", "没有工作区记录", "缺工作区记录")

diagnostics = "\n".join([
    f"{root}/src/a b/One.cs(3,4): error WHITESPACE: Fix whitespace formatting. Delete 2 characters. "
    f"[{root}/src/Lv6.Remark/Lv6.Remark.csproj]",
    "C:\\work\\src\\Two.cs(5,1): error ENCODING: Fix file encoding. [Lv6.Remark.Tests]",
    "/tmp/repo [review]/src/Three.cs(2,1): error FINALNEWLINE: Fix final newline. Insert '\\n'. [/tmp/repo [review]/src/Lv6.Remark.Tiff/Lv6.Remark.Tiff.csproj]",
    f"warn: {root}/src/a b/Three.cs(3,4): error WHITESPACE: not a diagnostic [Lv6.Remark]",
    f"  {root}/src/a b/Four.cs(3,4): error WHITESPACE: severity is not error [Lv6.Remark]",
]) + "\n"
found = [match["file"] for match in format.VIOLATION.finditer(diagnostics)]
assert found == [f"{root}/src/a b/One.cs", "C:\\work\\src\\Two.cs", "/tmp/repo [review]/src/Three.cs"], found
assert format.EXEMPT_GENERATED_FILES == frozenset({"src/Lv6.Remark/Localization/Strings.Designer.cs"})
rewritten = format.rewrite_scratch_paths(
    "/tmp/lv6-format-x/repo/src/A.cs /tmp/lv6-format-x/repo-backup/src/B.cs /tmp/alt/tmp/lv6-format-x/repo/C.cs",
    Path("/tmp/lv6-format-x/repo"),
    Path("/work/repo"),
)
assert rewritten == "/work/repo/src/A.cs /tmp/lv6-format-x/repo-backup/src/B.cs /tmp/alt/tmp/lv6-format-x/repo/C.cs", rewritten
assert len(format.solution_projects(Path("lv6-remark.sln").resolve())) == 5
print(format.PASSED)
'''


def format_cases():
    """C46–C56。空白格式门禁的结论、覆盖核对与失败方式；每次变更只发生在当前用例的仓库副本中。"""
    def step(label, code, changes=(), must=(), argv=(), first=False, **kwargs):
        return Step(label, code, list(changes), ["--evidence", FORMAT_EVIDENCE, *argv], script=FORMAT, must=list(must), **kwargs)

    def unchanged(rel):
        """工作区里的文件内容必须与步骤开始时一字不差。"""
        def verify(work, _):
            return [] if (work / rel).read_text(encoding="utf-8") == "stale\n" else [f"{rel} 被改写了"]
        return verify

    def evidence_has(*fragments, sources=0):
        """证据必须是格式化器的完整输出：含给定片段，配置来源行不少于 sources 行。"""
        def verify(work, _):
            path = work / FORMAT_EVIDENCE
            if not path.is_file():
                return [f"没有写出证据 {FORMAT_EVIDENCE}"]
            text = path.read_text(encoding="utf-8")
            problems = [f"证据里缺少：{piece}" for piece in fragments if piece not in text]
            found = text.count("is using configuration from '")
            if found < sources:
                problems.append(f"证据里配置来源只有 {found} 行，少于 {sources} 行")
            return problems
        return verify

    host_settings = {"LC_ALL": "zh_CN.UTF-8", "LANG": "zh_CN.UTF-8", "DOTNET_CLI_UI_LANGUAGE": "zh-CN",
                     "Configuration": "Debug", "Platform": "AnyCPU"}
    # 只在 Release x64 参与编译的源文件：默认（Debug）装载时不存在，按审计构建的配置装载才受检。
    release_item = (
        "\n  <ItemGroup>\n"
        "    <Compile Remove=\"ReleaseOnlyFormatProbe.cs\" />\n"
        "  </ItemGroup>\n"
        "  <ItemGroup Condition=\"'$(Configuration)' == 'Release' and '$(Platform)' == 'x64'\">\n"
        "    <Compile Include=\"ReleaseOnlyFormatProbe.cs\" />\n"
        "  </ItemGroup>\n</Project>"
    )
    # 假的 dotnet：模拟 --version 与 restore 成功，format 子命令的输出与退出码由副本里的夹具文件给定。
    fake_format = (
        "#!/bin/sh\n"
        "case \"$1\" in\n"
        "  --version) echo 11.0.100; exit 0;;\n"
        "  restore) exit 0;;\n"
        "esac\n"
        "echo \"Formatting code files in workspace '$(pwd)'.\"\n"
        "cat fake-out.txt\n"
        "exit \"$(cat fake-code.txt)\"\n"
    )
    fake_dotnet = [Put(FAKE_DOTNET, fake_format), Command(["chmod", "+x", FAKE_DOTNET])]
    fake_argv = ["--dotnet", FAKE_DOTNET]
    fake_violation = "/src/A.cs(1,1): error WHITESPACE: probe [p/p.csproj]\n"
    no_verdict = [GATE_OK, GATE_FAILED]
    # 独立于格式报告计算预期。五个项目共享一份 TiffFixture.cs，Strings.Designer.cs 单独核对。
    source_count = sum(name.startswith(("src/", "tests/")) and name.endswith(".cs")
                       for name in source_files(ROOT))
    covered = [GATE_OK, "5 个工程按 Release x64 装载", f"不少于解决方案编译项 {source_count + 1} 个"]

    def trailing(old):
        # 行 1 加行尾空白、文件末加两个空行：仓库 .editorconfig 没有启用这两类规则，格式化器不报告。
        return old.replace(FORMAT_PROBE_HEAD, FORMAT_PROBE_HEAD[:-1] + "   \n", 1) + "\n\n"

    return [
        Case("c46", "C46 干净副本通过与覆盖核对", [
            step("干净副本（未还原）通过与覆盖核对", 0, must=covered, verify=evidence_has(FORMAT_COMPLETE, sources=15))]),
        Case("c47", "C47 违规逐条报告、修复后通过", [
            step("缺文件末换行", 1, [Put(FORMAT_PROBE, lambda old: old.rstrip("\n"))],
                 [GATE_FAILED, "FINALNEWLINE", FORMAT_PROBE + "("], must_not=[GATE_OK]),
            step("CRLF 行尾", 1, [Restore(FORMAT_PROBE), Put(FORMAT_PROBE, lambda old: old.replace("\n", "\r\n", 1))],
                 [GATE_FAILED, "ENDOFLINE", FORMAT_PROBE + "("], must_not=[GATE_OK]),
            step("行尾空白与文件末空行不在校验范围", 0, [Restore(FORMAT_PROBE), Put(FORMAT_PROBE, trailing)], covered),
            step("改回后通过", 0, [Restore(FORMAT_PROBE)], covered)]),
        Case("c48", "C48 工程被跳过时判没能完成", [
            step("csproj 损坏时格式化器只给警告", 2, [Edit(TIFF_CSPROJ, "\n</Project>", "\n  <ItemGroup>\n</Project>")],
                 ["装载工作区时遇到警告", FORMAT_LOADED], must_not=no_verdict,
                 verify=evidence_has("Warnings were encountered while loading the workspace", FORMAT_COMPLETE)),
            step("修好后通过", 0, [Restore(TIFF_CSPROJ)], covered)]),
        Case("c49", "C49 解决方案引用的工程必须存在、参数必须有效", [
            step("指向不存在的工程", 2, [Edit("lv6-remark.sln", '"' + TIFF_CSPROJ.replace("/", "\\") + '"', '"tests/Lv6.Remark.Tiff.Tests\\Missing.csproj"')],
                 ["解决方案引用的工程不存在：tests/Lv6.Remark.Tiff.Tests/Missing.csproj"], must_not=no_verdict),
            step("解决方案不存在", 2, must=["找不到解决方案 missing.sln"], argv=["--solution", "missing.sln"], must_not=no_verdict),
            step("解决方案在仓库目录之外", 2, must=["不在仓库目录里"], argv=["--solution", "/tmp/lv6-outside/lv6-remark.sln"],
                 must_not=no_verdict),
            step("参数无效", 2, argv=["--nope"], must_not=no_verdict)]),
        Case("c50", "C50 调用方的区域设置与配置不影响结论", [
            step("中文区域设置加 Debug／AnyCPU 环境变量", 0, must=covered, env=host_settings,
                 verify=evidence_has(FORMAT_COMPLETE, "Formatted ", sources=15)),
            step("调用方关闭生成配置时不误报", 0, must=covered,
                 env={**host_settings, "GenerateMSBuildEditorConfigFile": "false"})]),
        Case("c51", "C51 证据写不下来时不给出结论", [
            step("证据路径不可写", 2, must=["证据写入失败"], argv=["--evidence", "/proc/nope/dotnet-format.txt"],
                 must_not=no_verdict)]),
        Case("c52", "C52 超时与找不到 dotnet", [
            step("格式化器超时", 2, must=["超时"], env={"LV6_STATIC_GATE_TIMEOUT": "1"}, must_not=no_verdict),
            step("dotnet 不存在", 2, must=["无法执行 /nonexistent/dotnet"], argv=["--dotnet", "/nonexistent/dotnet"],
                 must_not=no_verdict)]),
        Case("c53", "C53 覆盖核对与逐条诊断识别（合成输出）",
             [Step("覆盖核对的合成输出", 0, [], [FORMAT_COVERAGE_SELFTEST], script="-c", must=[GATE_OK])]),
        Case("c54", "C54 只在 Release x64 编译的源文件同样受检", [
            step("Release 专属文件缺末尾换行", 1,
                 [Put(RELEASE_PROBE, "namespace Lv6.Remark.Tiff.Tests;\n// probe"),
                  Edit(TIFF_TESTS_CSPROJ, "\n</Project>", release_item)],
                 [GATE_FAILED, "FINALNEWLINE", "ReleaseOnlyFormatProbe.cs("], must_not=[GATE_OK]),
            step("补上末尾换行后通过", 0, [Restore(TIFF_TESTS_CSPROJ), Delete(RELEASE_PROBE)], covered)]),
        Case("c55", "C55 格式化器异常退出时不下格式结论", [
            step("吐出诊断后异常退出", 2,
                 [*fake_dotnet, Put("fake-out.txt", fake_violation), Put("fake-code.txt", "74\n")],
                 ["没有跑完：退出码 74"], argv=fake_argv, must_not=no_verdict),
            step("报告了诊断却退出 0", 2,
                 [Put("fake-out.txt", fake_violation + "Formatted 0 of 1 files.\nFormat complete in 1ms.\n"),
                  Put("fake-code.txt", "0\n")],
                 ["却退出 0"], argv=fake_argv, must_not=no_verdict),
            step("完成记录与退出码不符", 2, [Put("fake-code.txt", "74\n")],
                 ["退出码 74 与输出不符"], argv=fake_argv, must_not=no_verdict)]),
        Case("c56", "C56 校验在临时副本里进行，工作区的中间产物不参与也不被改写", [
            step("obj 里有陈旧的设计时配置，未还原也通过", 0, [Put(STALE_EDITORCONFIG, "stale\n")], covered,
                 verify=unchanged(STALE_EDITORCONFIG)),
            step("还原之后结论相同，陈旧文件原样保留", 0, [Command(["dotnet", "restore", "lv6-remark.sln", "--nologo"], 0)],
                 covered, verify=unchanged(STALE_EDITORCONFIG))]),
        Case("c57", "C57 依赖还原结果的源码在独立与回执模式均受检且核对回执一致性", [
            step("独立入口：条件编译项缺末尾换行", 1,
                 [Put("src/Lv6.Remark.Tiff/R2AssetsProbe.cs", "namespace Lv6.Remark.Tiff;\n// probe"),
                  Edit("src/Lv6.Remark.Tiff/Lv6.Remark.Tiff.csproj", "\n</Project>",
                       '\n  <ItemGroup>\n    <Compile Remove="R2AssetsProbe.cs" />\n'
                       '    <Compile Include="R2AssetsProbe.cs" Condition="Exists(\'obj/project.assets.json\')" />\n  </ItemGroup>\n</Project>')],
                 [GATE_FAILED, "FINALNEWLINE", "R2AssetsProbe.cs("], must_not=[GATE_OK]),
            step("统一入口 --audit-dir：审计回执与副本一致且检出违规", 1,
                 [Command([sys.executable, "tools/check_boundaries.py", "build", "--results-dir", "artifacts/r3-audit"])],
                 [GATE_FAILED, "FINALNEWLINE", "R2AssetsProbe.cs("],
                 argv=["--audit-dir", "artifacts/r3-audit/audit"], must_not=[GATE_OK]),
            step("统一入口 --audit-dir：回执含副本缺失项时退出 2", 2,
                 [Command([sys.executable, "-c",
                           "import hashlib, json; from pathlib import Path; "
                           "p=Path('artifacts/r3-audit/audit/Lv6.Remark.Tiff.net10.0.receipt.json'); "
                           "d=json.loads(p.read_text()); "
                           "d['items']['Compile'].append({'include':'R2Ghost.cs','path':'src/Lv6.Remark.Tiff/R2Ghost.cs','defining_project':'','metadata':{}}); "
                           "p.write_text(json.dumps(d)); "
                           "m=Path('artifacts/r3-audit/audit/build.json'); md=json.loads(m.read_text()); "
                           "md['receipt_sha256'][p.name]=hashlib.sha256(p.read_bytes()).hexdigest(); "
                           "m.write_text(json.dumps(md))"])],
                 ["未进入校验副本"], argv=["--audit-dir", "artifacts/r3-audit/audit"], must_not=no_verdict),
            step("补全换行并重新审计后通过", 0,
                 [Put("src/Lv6.Remark.Tiff/R2AssetsProbe.cs", "namespace Lv6.Remark.Tiff;\n// probe\n"),
                  Command([sys.executable, "tools/check_boundaries.py", "build", "--results-dir", "artifacts/r3-audit-ok"])],
                 [GATE_OK, "5 个工程按 Release x64 装载", f"不少于解决方案编译项 {source_count + 2} 个", f"已逐文件核对 {source_count} 个编译源码"],
                 argv=["--audit-dir", "artifacts/r3-audit-ok/audit"])]),
        Case("c58", "C58 生成代码命名、头注释、受版本控制生成文件与局部配置覆写防护", [
            step("*.g.cs 命名缺末尾换行", 1,
                 [Put("src/Lv6.Remark.Tiff/R2Probe.g.cs", "namespace Lv6.Remark.Tiff;\n// gen")],
                 [GATE_FAILED, "FINALNEWLINE", "R2Probe.g.cs("], must_not=[GATE_OK]),
            step("// <auto-generated/> 头注释缺末尾换行", 1,
                 [Delete("src/Lv6.Remark.Tiff/R2Probe.g.cs"),
                  Put("src/Lv6.Remark.Tiff/R2HeaderProbe.cs", "// <auto-generated/>\nnamespace Lv6.Remark.Tiff;\n// hdr")],
                 [GATE_FAILED, "FINALNEWLINE", "R2HeaderProbe.cs("], must_not=[GATE_OK]),
            step("手写源码加 // <auto-generated/> 并删末尾换行", 1,
                 [Delete("src/Lv6.Remark.Tiff/R2HeaderProbe.cs"),
                  Put(FORMAT_PROBE, lambda old: "// <auto-generated/>\n" + old.rstrip("\n"))],
                 [GATE_FAILED, "FINALNEWLINE", FORMAT_PROBE + "("], must_not=[GATE_OK]),
            step("受版本控制的 Strings.Designer.cs 缺末尾换行", 1,
                 [Restore(FORMAT_PROBE),
                  Put("src/Lv6.Remark/Localization/Strings.Designer.cs", lambda old: old.rstrip("\r\n"))],
                 [GATE_FAILED, "FINALNEWLINE", "Strings.Designer.cs("], must_not=[GATE_OK]),
            step("子目录 .editorconfig 设 insert_final_newline=unset 静默跳过时退出 2", 2,
                 [Restore("src/Lv6.Remark/Localization/Strings.Designer.cs"),
                  Put("src/Lv6.Remark.Tiff/SubProbe/.editorconfig", "[*.cs]\ngenerated_code = true\ninsert_final_newline = unset\n"),
                  Put("src/Lv6.Remark.Tiff/SubProbe/SkipProbe.cs", "namespace Lv6.Remark.Tiff;\n// skip\n")],
                 ["无法确认", "SkipProbe.cs"], must_not=no_verdict)]),
        Case("c59", "C59 复制期间工作区并发编辑不可拼装假绿", [
            Step("复制 A 后篡改 A 并修复 Z 退出 2", 2, [], [
                "import sys, shutil\n"
                "from pathlib import Path\n"
                "sys.path.insert(0, 'tools')\n"
                "import check_format as cf\n"
                "repo = Path.cwd()\n"
                "real_copy = shutil.copy2\n"
                "first = repo / 'src/Lv6.Remark.Tiff/R2A.cs'\n"
                "second = repo / 'src/Lv6.Remark.Tiff/R2Z.cs'\n"
                "old_a, old_z = 'namespace R2;\\n// a\\n', 'namespace R2;\\n// z'\n"
                "first.write_text(old_a); second.write_text(old_z)\n"
                "def hook(src, dst):\n"
                "    res = real_copy(src, dst)\n"
                "    if Path(src) == first:\n"
                "        first.write_text(old_a.rstrip('\\n'))\n"
                "        second.write_text(old_z + '\\n')\n"
                "    return res\n"
                "cf.shutil.copy2 = hook\n"
                "sys.exit(cf.main(['--repo', str(repo), '--evidence', 'artifacts/format/race.txt']))\n"
            ], script="-c", must=["不一致"], must_not=no_verdict)]),
        Case("c60", "C60 仓库与临时目录含方括号时正确判违规与通过", [
            Step("带方括号目录中检出违规退 1 且干净目录退 0", 0, [], [
                "import os, shutil, subprocess, sys, tempfile\n"
                "from pathlib import Path\n"
                "src = Path.cwd()\n"
                "with tempfile.TemporaryDirectory(prefix='fmt-br [dir]-') as td:\n"
                "    troot = Path(td)\n"
                "    tmp_br = troot / 'tmp [scratch]'\n"
                "    tmp_br.mkdir()\n"
                "    repo_br = troot / 'repo [review]'\n"
                "    shutil.copytree(src, repo_br)\n"
                "    probe = repo_br / 'src/Lv6.Remark.Tiff/R2BracketProbe.cs'\n"
                "    probe.write_text('namespace Lv6.Remark.Tiff;\\n// bracket')\n"
                "    env = dict(os.environ, TMPDIR=str(tmp_br))\n"
                "    r1 = subprocess.run([sys.executable, 'tools/check_format.py', '--repo', str(repo_br), '--evidence', str(troot / 'ev1.txt')], cwd=repo_br, env=env, capture_output=True, text=True)\n"
                "    assert r1.returncode == 1 and 'FINALNEWLINE' in r1.stdout and 'R2BracketProbe.cs(' in r1.stdout, (r1.returncode, r1.stdout, r1.stderr)\n"
                "    probe.write_text('namespace Lv6.Remark.Tiff;\\n// bracket\\n')\n"
                "    r0 = subprocess.run([sys.executable, 'tools/check_format.py', '--repo', str(repo_br), '--evidence', str(troot / 'ev0.txt')], cwd=repo_br, env=env, capture_output=True, text=True)\n"
                "    assert r0.returncode == 0 and '结果：通过' in r0.stdout, (r0.returncode, r0.stdout, r0.stderr)\n"
                "print('结果：通过')\n"
            ], script="-c", must=[GATE_OK])]),
        Case("c61", "C61 中断后终止格式化器进程组且清理失败显式报告", [
            Step("SIGINT 与 SIGTERM 杀死进程组并清理副本，清理失败退 2", 0, [], [
                "import os, shutil, signal, subprocess, sys, tempfile, time\n"
                "from pathlib import Path\n"
                "repo = Path.cwd()\n"
                "with tempfile.TemporaryDirectory(prefix='fmt-int-') as td:\n"
                "    troot = Path(td)\n"
                "    wrapper = troot / 'fake-dotnet'\n"
                "    wrapper.write_text('#!/bin/sh\\ncase \"$1\" in\\n  --version) echo 11.0.100; exit 0;;\\n  restore) exit 0;;\\nesac\\nprintf \"%s %s\\n\" \"$$\" \"$PWD\" > \"$FAKE_DOTNET_MARKER\"\\nwhile [ ! -e \"$FAKE_DOTNET_RELEASE\" ]; do sleep .05; done\\nmkdir -p \"$PWD/obj/R2-recreated\"\\n')\n"
                "    wrapper.chmod(0o755)\n"
                "    for sig, name in ((signal.SIGINT, 'SIGINT'), (signal.SIGTERM, 'SIGTERM')):\n"
                "        stmp = troot / f'tmp-{name}'\n"
                "        stmp.mkdir()\n"
                "        marker = troot / f'{name}.marker'\n"
                "        release = troot / f'{name}.release'\n"
                "        env = dict(os.environ, TMPDIR=str(stmp), FAKE_DOTNET_MARKER=str(marker), FAKE_DOTNET_RELEASE=str(release))\n"
                "        p = subprocess.Popen([sys.executable, 'tools/check_format.py', '--dotnet', str(wrapper), '--evidence', str(troot / f'{name}.ev.txt')], cwd=repo, env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)\n"
                "        for _ in range(150):\n"
                "            if marker.exists(): break\n"
                "            time.sleep(0.02)\n"
                "        assert marker.exists(), name + ' wrapper did not start'\n"
                "        pid, loc = marker.read_text().strip().split(' ', 1)\n"
                "        p.send_signal(sig)\n"
                "        out, _ = p.communicate(timeout=10)\n"
                "        assert p.returncode != 0 and 'Traceback' not in out, (name, p.returncode, out)\n"
                "        try:\n"
                "            os.kill(int(pid), 0)\n"
                "            raise AssertionError(f'{name}: formatter process {pid} survived')\n"
                "        except ProcessLookupError:\n"
                "            pass\n"
                "        release.touch()\n"
                "        time.sleep(0.15)\n"
                "        assert not list(stmp.glob('lv6-format-*')), (name, list(stmp.glob('lv6-format-*')))\n"
                "        assert not Path(loc, 'obj/R2-recreated').exists(), name + ' recreated scratch'\n"
                "    sys.path.insert(0, 'tools')\n"
                "    import check_format as cf\n"
                "    real_rmtree = shutil.rmtree\n"
                "    def fail_rm(path, *a, **kw):\n"
                "        real_rmtree(path, *a, **kw)\n"
                "        raise PermissionError('injected rmtree failure')\n"
                "    cf.shutil.rmtree = fail_rm\n"
                "    try:\n"
                "        code = cf.main(['--repo', str(repo), '--evidence', str(troot / 'rm.ev.txt')])\n"
                "        assert code == 2, code\n"
                "    finally:\n"
                "        cf.shutil.rmtree = real_rmtree\n"
                "print('结果：通过')\n"
            ], script="-c", must=[GATE_OK, "无法清理临时校验目录"])]),
        Case("c62", "C62 不支持输入、SDK 语境、零字节码缓存与失败留证", [
            Step("符号链接、断链、子模块、仓外 Compile、同名工程、上级 global.json 与零 pycache", 0, [], [
                "import os, shutil, subprocess, sys, tempfile\n"
                "from pathlib import Path\n"
                "src = Path.cwd()\n"
                "def clone(dst):\n"
                "    shutil.copytree(src, dst)\n"
                "with tempfile.TemporaryDirectory(prefix='fmt-p3-') as td:\n"
                "    troot = Path(td)\n"
                "    # 1. 符号链接与断链\n"
                "    r1 = troot / 'r1'; clone(r1)\n"
                "    ext = troot / 'outside.cs'; ext.write_text('namespace Out;\\n')\n"
                "    (r1 / 'src/Lv6.Remark.Tiff/R2Sym.cs').symlink_to(ext)\n"
                "    res1 = subprocess.run([sys.executable, 'tools/check_format.py', '--evidence', str(troot / 'e1.txt')], cwd=r1, capture_output=True, text=True)\n"
                "    assert res1.returncode == 2 and '符号链接' in res1.stdout, (res1.returncode, res1.stdout)\n"
                "    (r1 / 'src/Lv6.Remark.Tiff/R2Sym.cs').unlink()\n"
                "    (r1 / 'src/Lv6.Remark.Tiff/R2Broken.cs').symlink_to(troot / 'missing.cs')\n"
                "    res1b = subprocess.run([sys.executable, 'tools/check_format.py', '--evidence', str(troot / 'e1b.txt')], cwd=r1, capture_output=True, text=True)\n"
                "    assert res1b.returncode == 2 and '符号链接' in res1b.stdout, (res1b.returncode, res1b.stdout)\n"
                "    # 2. Git 子模块条目\n"
                "    r2 = troot / 'r2'; clone(r2)\n"
                "    subprocess.run(['git', 'update-index', '--add', '--cacheinfo', '160000,1111111111111111111111111111111111111111,R2Sub'], cwd=r2, check=True)\n"
                "    res2 = subprocess.run([sys.executable, 'tools/check_format.py', '--evidence', str(troot / 'e2.txt')], cwd=r2, capture_output=True, text=True)\n"
                "    assert res2.returncode == 2 and '子模块' in res2.stdout, (res2.returncode, res2.stdout)\n"
                "    # 3. 仓外 Compile\n"
                "    r3 = troot / 'r3'; clone(r3)\n"
                "    cs3 = r3 / 'src/Lv6.Remark.Tiff/Lv6.Remark.Tiff.csproj'\n"
                "    cs3.write_text(cs3.read_text().replace('</Project>', '  <ItemGroup><Compile Include=\"../../../outside.cs\" /></ItemGroup>\\n</Project>'))\n"
                "    res3 = subprocess.run([sys.executable, 'tools/check_format.py', '--evidence', str(troot / 'e3.txt')], cwd=r3, capture_output=True, text=True)\n"
                "    assert res3.returncode == 2 and '仓库之外' in res3.stdout, (res3.returncode, res3.stdout)\n"
                "    # 4. 同名 MSBuildProjectName\n"
                "    r4 = troot / 'r4'; clone(r4)\n"
                "    cs4 = r4 / 'tests/Lv6.Remark.Tiff.Tests/Lv6.Remark.Tiff.Tests.csproj'\n"
                "    cs4.write_text(cs4.read_text().replace('</Project>', '  <PropertyGroup><MSBuildProjectName>Lv6.Remark.Tiff</MSBuildProjectName></PropertyGroup>\\n</Project>'))\n"
                "    res4 = subprocess.run([sys.executable, 'tools/check_format.py', '--evidence', str(troot / 'e4.txt')], cwd=r4, capture_output=True, text=True)\n"
                "    assert res4.returncode == 2 and ('同名工程' in res4.stdout or '装载工作区时遇到警告' in res4.stdout), (res4.returncode, res4.stdout)\n"
                "    # 5. 上级 global.json\n"
                "    anc = troot / 'anc'; anc.mkdir()\n"
                "    r5 = anc / 'repo'; clone(r5)\n"
                "    (anc / 'global.json').write_text('{\"sdk\":{\"version\":\"10.0.999\",\"rollForward\":\"disable\"}}')\n"
                "    res5 = subprocess.run([sys.executable, 'tools/check_format.py', '--evidence', str(troot / 'e5.txt')], cwd=r5, capture_output=True, text=True)\n"
                "    assert res5.returncode == 2 and 'dotnet --version' in res5.stdout, (res5.returncode, res5.stdout)\n"
                "    # 6. 裸 python3 不写 __pycache__ 且失败时仍写出证据\n"
                "    r6 = troot / 'r6'; clone(r6)\n"
                "    shutil.rmtree(r6 / 'tools/__pycache__', ignore_errors=True)\n"
                "    ev6 = troot / 'e6.txt'\n"
                "    res6 = subprocess.run([sys.executable, 'tools/check_format.py', '--dotnet', '/nonexistent/dotnet', '--evidence', str(ev6)], cwd=r6, capture_output=True, text=True)\n"
                "    assert res6.returncode == 2 and not (r6 / 'tools/__pycache__').exists() and ev6.is_file() and '未完成' in ev6.read_text(), (res6.returncode, ev6.exists())\n"
                "print('结果：通过')\n"
            ], script="-c", must=[GATE_OK])]),
    ]


# ---------------------------------------------------------------- 执行


def say(message: str = "") -> None:
    with PRINT_LOCK:
        print(message, flush=True)


def source_files(repo: Path) -> list[str]:
    listing = subprocess.run(
        ["git", "ls-files", "-co", "--exclude-standard", "-z"], cwd=repo, capture_output=True, check=True
    ).stdout
    names = sorted({name.decode("utf-8", "surrogateescape") for name in listing.split(b"\0") if name})
    return [name for name in names if (repo / name).is_file()]


def matrix_environment(work):
    env = dict(os.environ)
    if work != ROOT and work.is_relative_to(ROOT):
        # SDK 从每棵 Compile 树向上发现配置。嵌套副本须隔开承载它的仓库自己的根配置。
        env["CustomBeforeMicrosoftCommonTargets"] = str(work.parent / "matrix-parent.targets")
    return env


def prepare_copy(case_dir: Path, files: list[str]) -> Path:
    if case_dir.exists():
        shutil.rmtree(case_dir)
    work = case_dir / "repo"
    work.mkdir(parents=True)
    if work.is_relative_to(ROOT):
        from xml.sax.saxutils import quoteattr
        (case_dir / "matrix-parent.targets").write_text(
            '<Project><Target Name="RemoveMatrixHostConfig" BeforeTargets="CoreCompile"><ItemGroup>'
            f'<EditorConfigFiles Remove={quoteattr(str(ROOT / ".editorconfig"))} />'
            '</ItemGroup></Target></Project>', encoding="utf-8")
    for name in files:
        target = work / name
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(ROOT / name, target, follow_symlinks=True)
    git = ["git", "-c", "user.name=matrix", "-c", "user.email=matrix@example.invalid", "-c", "commit.gpgsign=false"]
    subprocess.run(["git", "init", "-q"], cwd=work, check=True, capture_output=True)
    subprocess.run([*git, "add", "-A"], cwd=work, check=True, capture_output=True)
    subprocess.run([*git, "commit", "-q", "-m", "matrix base"], cwd=work, check=True, capture_output=True)
    return work


def apply_change(change, work: Path) -> None:
    if isinstance(change, Edit):
        path = work / change.rel
        text = path.read_text(encoding="utf-8")
        if text.count(change.old) != 1:
            raise MatrixError(f"{change.rel}：锚点出现 {text.count(change.old)} 次，夹具应恰好命中一次")
        path.write_text(text.replace(change.old, change.new, 1), encoding="utf-8")
    elif isinstance(change, Put):
        path = work / change.rel
        text = change.text(path.read_text(encoding="utf-8")) if callable(change.text) else change.text
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(text, encoding="utf-8")
    elif isinstance(change, Delete):
        (work / change.rel).unlink()
    elif isinstance(change, Move):
        (work / change.dst).parent.mkdir(parents=True, exist_ok=True)
        shutil.move(str(work / change.src), str(work / change.dst))
    elif isinstance(change, Restore):
        shutil.copy2(ROOT / change.rel, work / change.rel)
    elif isinstance(change, Command):
        result = subprocess.run(change.args, cwd=work, env=matrix_environment(work), capture_output=True, text=True, errors="replace")
        if result.returncode != change.expect:
            raise MatrixError(f"夹具命令 {change.args} 退出码 {result.returncode}：{(result.stdout + result.stderr)[-400:]}")
    else:
        raise MatrixError(f"未知变更类型 {type(change).__name__}")


def run_step(step: Step, work: Path) -> tuple[int, str, float]:
    env = matrix_environment(work)
    env.pop("LV6_STATIC_GATE_TIMEOUT", None)
    env["MSBUILDDISABLENODEREUSE"] = "1"
    env["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"
    env["DOTNET_NOLOGO"] = "1"
    env.update(step.env)
    command = ["bash", CHECK, *step.argv] if step.script == CHECK else [sys.executable, step.script, *step.argv]
    started = time.monotonic()
    try:
        result = subprocess.run(command, cwd=work, env=env, capture_output=True, text=True, errors="replace", timeout=STEP_TIMEOUT)
        code, output = result.returncode, result.stdout + result.stderr
    except subprocess.TimeoutExpired as error:
        code, output = 124, f"矩阵自身超时（{STEP_TIMEOUT} 秒）。\n{error.stdout or ''}"
    return code, ANSI.sub("", output), time.monotonic() - started


def judge(step: Step, code: int, output: str, work: Path) -> list[str]:
    problems = []
    if code != step.expect:
        problems.append(f"退出码 {code}，应为 {step.expect}")
    if "Traceback" in output:
        problems.append("输出含 Traceback（未捕获异常）")
    for text in step.must:
        if text not in output:
            problems.append(f"缺少输出片段：{text}")
    for text in step.must_not:
        if text in output:
            problems.append(f"出现不该有的输出：{text}")
    if step.script != CHECK:
        if code == 0 and GATE_OK not in output and GATE_WRITTEN not in output:
            problems.append("退出 0 但没有「结果：通过」或「结果：基线已写入」")
        if code != 0 and (GATE_OK in output or GATE_WRITTEN in output):
            problems.append("非零退出却打印了通过／已写入")
    else:
        if code == 0 and CHECK_OK not in output:
            problems.append("退出 0 但没有「门禁通过」")
        if code != 0 and CHECK_OK in output:
            problems.append("非零退出却打印了门禁通过")
    if step.verify is not None:
        try:
            problems.extend(step.verify(work, output) or [])
        except Exception as error:  # noqa: BLE001 —— verify 自身出错也算矩阵问题
            problems.append(f"verify 抛出异常：{type(error).__name__}: {error}")
    return problems


def excerpt(output: str, limit: int = 60) -> list[str]:
    lines = output.splitlines()
    start = next((index for index, line in enumerate(lines) if "发现（" in line or line.startswith("错误：")), max(0, len(lines) - 40))
    return lines[start : start + limit]


def run_case(case: Case, run_dir: Path, files: list[str], keep: bool) -> tuple[bool, list[str], float]:
    started = time.monotonic()
    report = []
    ok = True
    case_dir = run_dir / case.name
    work = ROOT if case.real_workspace else prepare_copy(case_dir, files)
    try:
        for number, step in enumerate(case.steps, start=1):
            try:
                for change in step.changes:
                    apply_change(change, work)
                baseline = work / BASELINE
                before = baseline.read_bytes() if baseline.exists() else None
                code, output, seconds = run_step(step, work)
            except MatrixError as error:
                ok = False
                report.append(f"  步骤 {number}「{step.label}」：夹具错误：{error}")
                break
            (case_dir / "logs").mkdir(parents=True, exist_ok=True)
            (case_dir / "logs" / f"{number:02d}.txt").write_text(output, encoding="utf-8")
            problems = judge(step, code, output, work)
            if code and before != (baseline.read_bytes() if baseline.exists() else None):
                problems.append("拒绝后基线文件字节或存在性改变")
            with (case_dir / "steps.jsonl").open("a", encoding="utf-8") as log:
                log.write(json.dumps(dict(case=case.name, step=number, label=step.label, expected=step.expect,
                                          actual=code, seconds=seconds, must=step.must, must_not=step.must_not,
                                          verify=bool(step.verify), problems=problems,
                                          sha256=hashlib.sha256(output.encode()).hexdigest()), ensure_ascii=False) + "\n")
            if problems:
                ok = False
                report.append(f"  步骤 {number}「{step.label}」（{seconds:.0f} 秒，脚本 {step.script} {' '.join(step.argv)}）：")
                report.extend(f"    ✘ {problem}" for problem in problems)
                report.extend(f"    | {line[:400]}" for line in excerpt(output))
                break
            report.append(f"  步骤 {number}「{step.label}」：{code}（{seconds:.0f} 秒）")
    finally:
        if not case.real_workspace and ok and not keep:
            shutil.rmtree(work, ignore_errors=True)
    if not ok and not case.real_workspace:
        report.append(f"  用例目录保留：{case_dir}")
    return ok, report, time.monotonic() - started


def main(argv=None) -> int:
    parser = argparse.ArgumentParser(description="架构边界 A 组、诊断基线 B 组与空白格式 C 组封闭矩阵")
    parser.add_argument("--jobs", type=int, default=4, help="并行用例数（默认 4）")
    parser.add_argument("--only", default="", help="只跑这些用例，逗号分隔（如 a05,a06）")
    parser.add_argument("--keep", action="store_true", help="保留全部用例目录（含通过的）")
    parser.add_argument("--list", action="store_true", help="只列出用例")
    parser.add_argument("--skip-real", action="store_true", help="跳过 a01（真实工作区）")
    options = parser.parse_args(argv)

    try:
        all_cases = cases() + diagnostic_cases() + format_cases()
    except MatrixError as error:
        say(f"矩阵自身出错：{error}")
        return 2
    if options.list:
        for case in all_cases:
            say(f"{case.name}  {case.title}（{len(case.steps)} 步）")
        isolated = [case for case in all_cases if not case.real_workspace]
        say(f"{len(isolated)} 个隔离用例／{sum(len(c.steps) for c in isolated)} 步，加 A01 四轮"
            f"共 {len(all_cases)} 例／{sum(len(c.steps) for c in all_cases)} 步")
        return 0
    wanted = {name.strip() for name in options.only.split(",") if name.strip()}
    unknown = wanted - {case.name for case in all_cases}
    if unknown:
        say(f"未知用例：{', '.join(sorted(unknown))}（可用 --list 查看）")
        return 2
    selected = [case for case in all_cases if not wanted or case.name in wanted]
    if options.skip_real:
        selected = [case for case in selected if not case.real_workspace]

    run_dir = WORK_PARENT / time.strftime("%Y%m%d-%H%M%S")
    run_dir.mkdir(parents=True, exist_ok=True)
    files = source_files(ROOT)
    say(f"矩阵：{len(selected)} 个用例，{options.jobs} 路并行；副本取 {len(files)} 个文件；运行目录 {run_dir}")

    copies = [case for case in selected if not case.real_workspace]
    reals = [case for case in selected if case.real_workspace]
    results = {}
    with ThreadPoolExecutor(max_workers=max(1, options.jobs)) as pool:
        futures = {pool.submit(run_case, case, run_dir, files, options.keep): case for case in copies}
        for future in as_completed(futures):
            case = futures[future]
            try:
                ok, report, seconds = future.result()
            except Exception as error:  # noqa: BLE001 —— 矩阵自身出错也要报告其余用例
                ok, report, seconds = False, [f"  矩阵自身出错：{type(error).__name__}: {error}"], 0.0
            results[case.name] = ok
            say(f"[{'PASS' if ok else 'FAIL'}] {case.name} {case.title}（{seconds:.0f} 秒）")
            for line in report:
                say(line)
    for case in reals:
        ok, report, seconds = run_case(case, run_dir, files, options.keep)
        results[case.name] = ok
        say(f"[{'PASS' if ok else 'FAIL'}] {case.name} {case.title}（{seconds:.0f} 秒）")
        for line in report:
            say(line)

    failed = [case.name for case in selected if not results[case.name]]
    say(f"矩阵结果：{len(selected) - len(failed)}/{len(selected)} 个用例符合预期" + (f"；不符：{', '.join(failed)}" if failed else ""))
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
