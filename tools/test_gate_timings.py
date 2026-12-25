#!/usr/bin/env python3
"""build/test-timings.py 的隔离单元测试：零构建、零门禁，只用临时目录里按真实 TRX 结构拼的夹具。

覆盖：
- 真实格式：UTF-8 BOM、TeamTest 默认命名空间（以及无命名空间、别的命名空间）、Times 七位小数与时区、
  理论用例（多条 UnitTest 共用一个 TestMethod）、带参数的 testName、带 Output 的结果、未关联结果、
  NotExecuted、Failed、ResultSummary/Counters/TestEntries/TestLists/RunInfos/CollectorDataEntries；
- 聚合：次数、最慢、累计；墙钟与用例累计分开；类与方法按累计降序，方法只留前 40 条并记入榜线；
- 历史：首轮读上轮旧版 TRX 作基线；已有 timings.json 时沿用并截到 5 轮；损坏、模式不同、坏轮次只告警；
- 隐私：用例参数、机器名、用户名、路径不进任何输出；
- 异常：参数错误、bundle 缺失、TRX 缺失或截断、stages.tsv 缺失退出 2；stages.tsv 坏行只告警；
- 不写上轮目录。

运行：python3 -m unittest tools/test_gate_timings.py -v
"""

from __future__ import annotations

import importlib.util
import json
import shutil
import subprocess
import sys
import tempfile
import unittest
from html import escape
from pathlib import Path

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[1]
SCRIPT = ROOT / "build" / "test-timings.py"
SPEC = importlib.util.spec_from_file_location("test_timings", SCRIPT)
timings = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(timings)

NAMESPACE = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"
LIST = "8c84fa94-04c1-424b-9868-57a2d4851a1d"
THUMB = "Lv6.Remark.Tests.Browser.ThumbnailTests"
REFRESH = "Lv6.Remark.Tests.Browser.BrowserAutoRefreshTests"
TRANSFER = "Lv6.Remark.Tests.Browser.BrowserTransferInputTests"
CODEC = "Lv6.Remark.Tiff.Tests.FtifCodecTests"
THEORY = "ThumbnailEdgeUsesSelectedSizeAndDpi"
PREMOUNT = "PreMountSameDirectoryReloadDoesNotSuppressFallbackTreeDiff"
R12 = "R12LateFailurePreservesRecreatedSamePathSelection"
STAGES = "audit-build\t12\nformat\t10\nboundaries\t1\ntest-tiff\t5\ntest-main\t630\npublish-dry-run\t2\n"
NONE = object()
_serial = 0


def guid():
    global _serial
    _serial += 1
    return f"{_serial:08x}-0000-4000-8000-000000000000"


def trx(times, results, definitions, total=None, namespace=NAMESPACE, outcome="Completed"):
    """按 xUnit v3 VSTest 适配器写出的真实 TRX 结构拼一份内容（含 BOM）。

    times: (creation, queuing, start, finish)；results: [(testId, testName, duration, outcome, outputXml)]；
    definitions: [(id, UnitTest name, className, methodName)]。
    """
    creation, queuing, start, finish = times
    results_xml = "".join(
        f'    <UnitTestResult executionId="{guid()}" testId="{test_id}" testName="{escape(name)}" '
        f'computerName="ci-runner" duration="{duration}" startTime="{start}" endTime="{finish}" '
        f'testType="13cdc9d9-ddb5-4fa4-a97d-d965ccfc6d4b" outcome="{result_outcome}" testListId="{LIST}" '
        f'relativeResultsDirectory="dir"'
        + (f'>\n      <Output>{output}</Output>\n    </UnitTestResult>\n' if output else " />\n")
        for test_id, name, duration, result_outcome, output in results)
    definitions_xml = "".join(
        f'    <UnitTest name="{escape(name)}" storage="/ci/work/lv6.remark.tests.dll" id="{test_id}">\n'
        f'      <Execution id="{guid()}" />\n'
        f'      <TestMethod codeBase="/ci/work/Lv6.Remark.Tests.dll" '
        f'adapterTypeName="executor://xunit/VsTestRunner3/netcore/" className="{escape(class_name)}" '
        f'name="{escape(method)}" />\n'
        f'    </UnitTest>\n'
        for test_id, name, class_name, method in definitions)
    entries_xml = "".join(f'    <TestEntry testId="{test_id}" executionId="{guid()}" testListId="{LIST}" />\n'
                          for test_id, *_ in results)
    total = len(results) if total is None else total
    return (
        "\ufeff<?xml version=\"1.0\" encoding=\"utf-8\"?>\n"
        f'<TestRun id="{guid()}" name="@ci-runner 2026-12-21 22:42:55" {f"xmlns={chr(34) + namespace + chr(34)}" if namespace else ""}>\n'
        f'  <Times creation="{creation}" queuing="{queuing}" start="{start}" finish="{finish}" />\n'
        '  <TestSettings name="default" id="020fe291-e322-47dd-b662-bb708c89265f">\n'
        '    <Deployment runDeploymentRoot="_ci-runner_2026-12-21_22_42_55" />\n'
        '  </TestSettings>\n'
        f'  <Results>\n{results_xml}  </Results>\n'
        f'  <TestDefinitions>\n{definitions_xml}  </TestDefinitions>\n'
        f'  <TestEntries>\n{entries_xml}  </TestEntries>\n'
        f'  <TestLists>\n    <TestList name="Results Not in a List" id="{LIST}" />\n'
        '    <TestList name="All Loaded Results" id="19431567-8539-422a-85d7-44ee4e166bda" />\n  </TestLists>\n'
        f'  <ResultSummary outcome="{outcome}">\n'
        f'    <Counters total="{total}" executed="{total}" passed="{total}" failed="0" error="0" timeout="0" '
        'aborted="0" inconclusive="0" passedButRunAborted="0" notRunnable="0" notExecuted="0" disconnected="0" '
        'warning="0" completed="0" inProgress="0" pending="0" />\n'
        '    <Output>\n      <StdOut>[xUnit.net 00:00:00.00] xUnit.net VSTest Adapter v3.1.4+50e68bbb8b '
        '(64-bit .NET 10.0.15)</StdOut>\n    </Output>\n'
        '    <RunInfos>\n      <RunInfo computerName="ci-runner" outcome="Warning" '
        'timestamp="2026-12-21T22:53:20.8943335+08:00">\n        <Text>Data collector \'Blame\' message: All '
        'tests finished running, Sequence file will not be generated.</Text>\n      </RunInfo>\n    </RunInfos>\n'
        '    <CollectorDataEntries>\n      <Collector agentName="ci-runner" '
        'uri="datacollector://microsoft/CoverletCodeCoverage/1.0" collectorDisplayName="XPlat code coverage">\n'
        '        <UriAttachments>\n          <UriAttachment>\n            <A href="ci-runner/coverage.cobertura.xml">'
        '</A>\n          </UriAttachment>\n        </UriAttachments>\n      </Collector>\n    </CollectorDataEntries>\n'
        '  </ResultSummary>\n</TestRun>\n')


def many_methods(count):
    """一个类里 count 个方法，第 i 个用时 i 秒：用于核对方法榜截断与入榜线。"""
    times = ("2026-12-21T22:42:55.3069566+08:00", "2026-12-21T22:42:55.3069566+08:00",
             "2026-12-21T22:42:51.1857582+08:00", "2026-12-21T22:53:20.9053565+08:00")
    results = [(f"m{i:06d}", f"{THUMB}.Method{i}(x: {i})", f"00:00:{i:02d}", "Passed", "") for i in range(1, count + 1)]
    definitions = [(f"m{i:06d}", f"{THUMB}.Method{i}(x: {i})", THUMB, f"Method{i}") for i in range(1, count + 1)]
    return trx(times, results, definitions)


TIMES_NOW = ("2026-12-21T22:42:55.3069566+08:00", "2026-12-21T22:42:55.3069566+08:00",
             "2026-12-21T22:42:51.1857582+08:00", "2026-12-21T22:53:20.9053565+08:00")
TIMES_OLD = ("2026-12-21T21:00:00.0000000+08:00", "2026-12-21T21:00:00.0000000+08:00",
             "2026-12-21T21:00:00.0000000+08:00", "2026-12-21T21:10:40.0000000+08:00")

MAIN_NOW = trx(
    TIMES_NOW,
    [
        ("b2b0ab87", f"{THUMB}.{THEORY}(width: 168, dpi: 1.5, expected: 256)", "00:00:00.0083582", "Passed", ""),
        ("6712e89e", f"{REFRESH}.{PREMOUNT}", "00:00:00.0779820", "Passed", ""),
        ("00755499", f'{TRANSFER}.{R12}(mode: "canonical", useSyncContextProbe: False)', "00:00:00.1374298", "Passed",
         "<StdOut>hello &amp; bye</StdOut>"),
        ("ffff0000", f'{THUMB}.{THEORY}(width: 1920, dpi: 2, expected: "/ci/secret.png")', "00:00:01.2500000",
         "Failed", "<ErrorInfo><Message>secret expected: 256</Message></ErrorInfo>"),
        ("nnnn0000", f"{THUMB}.SkipMe", "00:00:00", "NotExecuted", ""),
        ("deadbeef", "Lv6.Remark.Tests.GhostTests.Orphan", "00:00:02.5000000", "Passed", ""),
    ],
    [
        ("b2b0ab87", f"{THUMB}.{THEORY}(width: 168, dpi: 1.5, expected: 256)", THUMB, THEORY),
        ("6712e89e", f"{REFRESH}.{PREMOUNT}", REFRESH, PREMOUNT),
        ("00755499", f'{TRANSFER}.{R12}(mode: "canonical", useSyncContextProbe: False)', TRANSFER, R12),
        ("ffff0000", f'{THUMB}.{THEORY}(width: 1920, dpi: 2, expected: "/ci/secret.png")', THUMB, THEORY),
        ("nnnn0000", f"{THUMB}.SkipMe", THUMB, "SkipMe"),
    ])
MAIN_OLD = trx(
    TIMES_OLD,
    [
        ("b2b0ab87", f"{THUMB}.{THEORY}(width: 168, dpi: 1.5, expected: 256)", "00:00:00.0083582", "Passed", ""),
        ("6712e89e", f"{REFRESH}.{PREMOUNT}", "00:00:00.5000000", "Passed", ""),
        ("nnnn0000", f"{THUMB}.SkipMe", "00:00:00", "NotExecuted", ""),
    ],
    [
        ("b2b0ab87", f"{THUMB}.{THEORY}(width: 168, dpi: 1.5, expected: 256)", THUMB, THEORY),
        ("6712e89e", f"{REFRESH}.{PREMOUNT}", REFRESH, PREMOUNT),
        ("nnnn0000", f"{THUMB}.SkipMe", THUMB, "SkipMe"),
    ])
TIFF_NOW = trx(("2026-12-21T22:20:01.0000000+08:00",) * 2 + ("2026-12-21T22:20:01.0000000+08:00", "2026-12-21T22:20:06.5000000+08:00"),
               [("c0000001", f"{CODEC}.RoundTrips", "00:00:04.0000000", "Passed", "")],
               [("c0000001", f"{CODEC}.RoundTrips", CODEC, "RoundTrips")])
TIFF_OLD = trx(("2026-12-21T21:00:00.0000000+08:00",) * 3 + ("2026-12-21T21:00:06.0000000+08:00",),
               [("c0000001", f"{CODEC}.RoundTrips", "00:00:04.2000000", "Passed", "")],
               [("c0000001", f"{CODEC}.RoundTrips", CODEC, "RoundTrips")])


def history_round(index, classes=None):
    return {"source": "bundle", "finishedAt": f"2026-12-{10 + index:02d}T22:53:20.9053565+08:00",
            "stages": {"build": 10 + index}, "stageTotal": 10 + index,
            "suites": {"Lv6.Remark.Tiff.Tests": {"wall": 6.0, "n": 1, "sum": 4.0, "max": 4.0},
                       "Lv6.Remark.Tests": {"wall": 600.0 + index, "n": 100, "sum": 500.0, "max": 3.0,
                                            "outcomes": {"Passed": 100}}},
            "classes": {THUMB: {"n": 3, "sum": 1.0, "max": 0.5}} if classes is None else classes,
            "methods": {f"{THUMB}.{THEORY}": {"n": 2, "sum": 0.5, "max": 0.25}}, "methodCut": None}


def history(rounds, mode="full", schema=1):
    return json.dumps({"schema": schema, "mode": mode, "rounds": rounds})


def snapshot(directory):
    return {str(path.relative_to(directory)): path.read_bytes()
            for path in sorted(Path(directory).rglob("*")) if path.is_file()}


class HelperTests(unittest.TestCase):
    """不启进程，直接核对解析函数。"""

    def test_parse_duration(self):
        self.assertAlmostEqual(0.0083582, timings.parse_duration("00:00:00.0083582"))
        self.assertAlmostEqual(93784.5, timings.parse_duration("1.02:03:04.5"))
        self.assertEqual(3723.0, timings.parse_duration("1:02:03"))
        self.assertEqual(0.0, timings.parse_duration("00:00:00"))
        for bad in ("", None, "abc", "00:00", "1.2.3", "-1:00:00", "00:00:00."):
            with self.subTest(bad=bad):
                self.assertIsNone(timings.parse_duration(bad))

    def test_parse_time(self):
        start = "2026-12-21T22:42:51.1857582+08:00"
        finish = "2026-12-21T22:53:20.9053565+08:00"
        self.assertAlmostEqual(629.7195983, timings.parse_time(finish) - timings.parse_time(start), places=5)
        self.assertAlmostEqual(629.7195983 - 5 * 3600, timings.parse_time(finish.replace("+08:00", "Z"))
                               - timings.parse_time(start.replace("+08:00", "-05:00")), places=5)
        self.assertEqual(1200, timings.parse_time("2026-11-01T01:10:00-05:00")
                         - timings.parse_time("2026-11-01T01:50:00-04:00"))
        for bad in ("", None, "garbage", "2026-13-40T00:00:00", "20261221T220000"):
            with self.subTest(bad=bad):
                self.assertIsNone(timings.parse_time(bad))

    def test_local_strips_namespace(self):
        self.assertEqual("UnitTestResult", timings.local(f"{{{NAMESPACE}}}UnitTestResult"))
        self.assertEqual("UnitTestResult", timings.local("UnitTestResult"))

    def test_trx_without_or_foreign_namespace(self):
        for namespace in ("", "urn:other"):
            with self.subTest(namespace=namespace), tempfile.TemporaryDirectory() as tmp:
                path = Path(tmp) / "x.trx"
                path.write_bytes(trx(TIMES_NOW, [("a", f"{THUMB}.A", "00:00:02", "Passed", "")], [("a", f"{THUMB}.A", THUMB, "A")],
                                     namespace=namespace).encode("utf-8"))
                parsed = timings.parse_trx(path)
                self.assertEqual((1, 2.0, 0), (parsed["n"], parsed["sum"], parsed["unmapped"]))
                self.assertEqual([1, 2.0, 2.0], parsed["methods"][f"{THUMB}.A"])

    def test_method_parameters_in_test_method_name_are_cut(self):
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "x.trx"
            path.write_bytes(trx(TIMES_NOW, [("a", f"{THUMB}.A(x: 1)", "00:00:01", "Passed", "")],
                                  [("a", f"{THUMB}.A(x: 1)", THUMB, "A(x: 1)")]).encode("utf-8"))
            parsed = timings.parse_trx(path)
            self.assertEqual([f"{THUMB}.A"], list(parsed["methods"]))

    def test_evidence_errors(self):
        with tempfile.TemporaryDirectory() as tmp:
            directory = Path(tmp)
            with self.assertRaises(timings.EvidenceError):
                timings.parse_trx(directory / "missing.trx")
            (directory / "Lv6.Remark.Tests.trx").write_bytes(MAIN_NOW[:-300].encode("utf-8"))
            with self.assertRaisesRegex(timings.EvidenceError, "不是合法的 XML"):
                timings.parse_trx(directory / "Lv6.Remark.Tests.trx")
            warnings = []
            self.assertIsNone(timings.build_round(directory, {}, "legacy-trx", warnings, strict=False, label="上轮"))
            self.assertEqual(2, len(warnings))
            with self.assertRaises(timings.EvidenceError):
                timings.build_round(directory, {}, "bundle", [], strict=True, label="本轮")

    def test_incomplete_trx_only_warns(self):
        with tempfile.TemporaryDirectory() as tmp:
            directory = Path(tmp)
            (directory / "Lv6.Remark.Tiff.Tests.trx").write_bytes(TIFF_NOW.encode("utf-8"))
            (directory / "Lv6.Remark.Tests.trx").write_bytes(
                trx(TIMES_NOW, [("a", f"{THUMB}.A", "bogus", "Passed", "")], [], total=7, outcome="Failed").encode("utf-8"))
            warnings = []
            round_ = timings.build_round(directory, {}, "bundle", warnings, strict=True, label="本轮")
            self.assertEqual(1, timings.parse_trx(directory / "Lv6.Remark.Tests.trx")["unmapped"])
            self.assertEqual(4, len(warnings))
            self.assertIn("Counters.total 7 不一致", warnings[0])
            self.assertIn("没有正常结束", warnings[1])
            self.assertIn("1 条结果关联不到 TestMethod", warnings[2])
            self.assertIn("没有可解析的 duration", warnings[3])


class CommandLineTests(unittest.TestCase):
    def setUp(self):
        self.root = Path(tempfile.mkdtemp(prefix="lv6-timings-"))
        self.addCleanup(shutil.rmtree, self.root, True)

    def directory(self, name, main=NONE, tiff=NONE, stages=NONE, timings_json=NONE):
        directory = self.root / name
        directory.mkdir()
        for filename, content in (("Lv6.Remark.Tests.trx", main), ("Lv6.Remark.Tiff.Tests.trx", tiff),
                                  ("stages.tsv", stages), ("timings.json", timings_json)):
            if content is not NONE:
                (directory / filename).write_bytes(content.encode("utf-8"))
        return directory

    def bundle(self, name="bundle", **overrides):
        options = {"stages": STAGES, "main": MAIN_NOW, "tiff": TIFF_NOW, **overrides}
        return self.directory(name, **options)

    def run_cli(self, bundle, previous, mode="full"):
        result = subprocess.run([sys.executable, str(SCRIPT), str(bundle), str(previous), mode],
                                capture_output=True, text=True, encoding="utf-8")
        self.assertIn(result.returncode, (0, 2), result.stderr)
        return result

    def test_first_run_reads_legacy_trx_as_baseline(self):
        previous = self.directory("previous", main=MAIN_OLD, tiff=TIFF_OLD)
        before = snapshot(previous)
        bundle = self.bundle()
        result = self.run_cli(bundle, previous)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual(before, snapshot(previous))
        self.assertEqual({"timings.json", "timings.md", "Lv6.Remark.Tests.trx", "Lv6.Remark.Tiff.Tests.trx", "stages.tsv"},
                         set(snapshot(bundle)))

        text = (bundle / "timings.json").read_text(encoding="utf-8")
        document = json.loads(text)
        self.assertEqual(4, len(text.splitlines()), "头部一行、每轮一行、结尾一行")
        self.assertEqual((1, "full"), (document["schema"], document["mode"]))
        legacy, current = document["rounds"]
        self.assertEqual(("legacy-trx", {}, None), (legacy["source"], legacy["stages"], legacy["stageTotal"]))
        self.assertEqual({"wall": 640.0, "n": 3, "sum": 0.508}, {k: legacy["suites"]["Lv6.Remark.Tests"][k] for k in ("wall", "n", "sum")})
        self.assertEqual("bundle", current["source"])
        self.assertEqual("2026-12-21T22:53:20.9053565+08:00", current["finishedAt"])
        self.assertEqual({"audit-build": 12, "format": 10, "boundaries": 1, "test-tiff": 5, "test-main": 630, "publish-dry-run": 2},
                         current["stages"])
        self.assertEqual(660, current["stageTotal"])
        suite = current["suites"]["Lv6.Remark.Tests"]
        self.assertEqual({"wall": 629.72, "n": 6, "sum": 3.974, "max": 2.5, "outcomes": {"Passed": 4, "Failed": 1, "NotExecuted": 1}},
                         {k: suite[k] for k in ("wall", "n", "sum", "max", "outcomes")})
        self.assertEqual([CODEC, THUMB, TRANSFER, REFRESH], list(current["classes"]))
        self.assertEqual({"n": 3, "sum": 1.258, "max": 1.25}, current["classes"][THUMB])
        self.assertEqual([f"{CODEC}.RoundTrips", f"{THUMB}.{THEORY}", f"{TRANSFER}.{R12}", f"{REFRESH}.{PREMOUNT}",
                          f"{THUMB}.SkipMe"], list(current["methods"]))
        self.assertEqual({"n": 2, "sum": 1.258, "max": 1.25}, current["methods"][f"{THUMB}.{THEORY}"])
        self.assertIsNone(current["methodCut"])

        markdown = (bundle / "timings.md").read_text(encoding="utf-8")
        for line in (
            "同模式历史 2 轮（最多保留 5 轮），上轮基线来自旧版 TRX（没有阶段耗时）。",
            "| 1 | legacy-trx | 2026-12-21T21:10:40.0000000+08:00 | — | 6.00 | 640.00 |",
            "| 2 | bundle | 2026-12-21T22:53:20.9053565+08:00 | 660.00 | 5.50 | 629.72 |",
            "| audit-build | 12 | — | — |",
            "| **合计** | **660** | **—** | **—** |",
            "| Lv6.Remark.Tiff.Tests | 1 | 通过 1／其他 0 | 5.50 | 6.00 | 4.00 | 4.20 | -0.20 |",
            "| Lv6.Remark.Tests | 6 | 通过 4／其他 2 | 629.72 | 640.00 | 3.97 | 0.51 | +3.47 |",
            f"| `{CODEC}` | 1 | 4.00 | 4.00 | -0.20 |",
            f"| `{THUMB}` | 2→3 | 1.26 | 1.25 | +1.25 |",
            f"| `{TRANSFER}` | 1 | 0.14 | 0.14 | 新增 |",
            f"| `{REFRESH}` | 1 | 0.08 | 0.08 | -0.42 |",
            f"| `{CODEC}.RoundTrips` | 1 | 4.00 | 4.00 | -0.20 |",
            f"| `{THUMB}.{THEORY}` | 1→2 | 1.26 | 1.25 | +1.25 |",
            f"| `{TRANSFER}.{R12}` | 1 | 0.14 | 0.14 | 上轮没有 |",
            "- 本轮 Lv6.Remark.Tests.trx 有 1 条结果关联不到 TestMethod，只计入套件累计",
        ):
            with self.subTest(line=line):
                self.assertIn(line, markdown)
        self.assertNotIn("上轮只保留", markdown, "旧版 TRX 基线没有截断过方法榜")

        self.assertEqual([
            "门禁耗时（full）：阶段合计 660.00 s；Lv6.Remark.Tiff.Tests 墙钟 5.50 s／用例累计 4.00 s（1 例）；"
            "Lv6.Remark.Tests 墙钟 629.72 s／用例累计 3.97 s（6 例）",
            "最慢的前 5 组类（累计 s；括号内为较上轮增量与样本数）：",
            f"  1. {CODEC} 4.00（-0.20，样本 1）",
            f"  2. {THUMB} 1.26（+1.25，样本 2→3）",
            f"  3. {TRANSFER} 0.14（新增，样本 1）",
            f"  4. {REFRESH} 0.08（-0.42，样本 1）",
            "最慢的前 5 组方法（累计 s；括号内为较上轮增量与样本数）：",
            f"  1. {CODEC}.RoundTrips 4.00（-0.20，样本 1）",
            f"  2. {THUMB}.{THEORY} 1.26（+1.25，样本 1→2）",
            f"  3. {TRANSFER}.{R12} 0.14（上轮没有，样本 1）",
            f"  4. {REFRESH}.{PREMOUNT} 0.08（-0.42，样本 1）",
            f"  5. {THUMB}.SkipMe 0.00（+0.00，样本 1）",
        ], result.stdout.splitlines())
        self.assertEqual("test-timings 警告：本轮 Lv6.Remark.Tests.trx 有 1 条结果关联不到 TestMethod，只计入套件累计\n",
                         result.stderr)

    def test_trx_without_times_leaves_wall_unknown(self):
        bundle = self.bundle(main=MAIN_NOW.replace("<Times ", "<NoTimes "))
        result = self.run_cli(bundle, self.root / "nothing")
        self.assertEqual(0, result.returncode, result.stderr)
        suite = json.loads((bundle / "timings.json").read_text(encoding="utf-8"))["rounds"][0]["suites"]["Lv6.Remark.Tests"]
        self.assertEqual((None, 6, 3.974), (suite["wall"], suite["n"], suite["sum"]))
        self.assertIn("test-timings 警告：本轮 Lv6.Remark.Tests.trx 缺少可解析的 Times，墙钟未知\n", result.stderr)
        self.assertIn("| 1 | bundle | 2026-12-21T22:20:06.5000000+08:00 | 660.00 | 5.50 | — |",
                      (bundle / "timings.md").read_text(encoding="utf-8"))
        self.assertIn("Lv6.Remark.Tests 墙钟 — s／用例累计 3.97 s（6 例）", result.stdout)

    def test_parameters_hosts_and_paths_never_leak(self):
        previous = self.directory("previous", main=MAIN_OLD, tiff=TIFF_OLD)
        bundle = self.bundle()
        result = self.run_cli(bundle, previous)
        self.assertEqual(0, result.returncode, result.stderr)
        outputs = result.stdout + result.stderr + (bundle / "timings.json").read_text(encoding="utf-8") \
            + (bundle / "timings.md").read_text(encoding="utf-8")
        for secret in ("width:", "1920", "secret", "expected", "canonical", "ci-runner", "/ci/", "hello &amp;",
                       "GhostTests", "storage=", "codeBase", "useSyncContextProbe", "lv6.remark.tests.dll", "22:42:55"):
            with self.subTest(secret=secret):
                self.assertNotIn(secret, outputs)
        self.assertIn(THEORY, outputs)
        self.assertIn(THUMB, outputs)

    def test_existing_history_is_reused_and_capped_at_five_rounds(self):
        rounds = [history_round(i) for i in range(5)]
        rounds[2]["classes"] = {**rounds[2]["classes"], "Bad": {"n": 1, "sum": "oops", "max": 1}}
        previous = self.directory("previous", timings_json=history(rounds))
        before = snapshot(previous)
        bundle = self.bundle()
        result = self.run_cli(bundle, previous)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual(before, snapshot(previous))
        document = json.loads((bundle / "timings.json").read_text(encoding="utf-8"))
        self.assertEqual(5, len(document["rounds"]))
        self.assertEqual([rounds[i]["finishedAt"] for i in range(1, 5)], [r["finishedAt"] for r in document["rounds"][:4]])
        self.assertEqual("bundle", document["rounds"][-1]["source"])
        self.assertEqual({THUMB: {"n": 3, "sum": 1.0, "max": 0.5}}, document["rounds"][1]["classes"])
        markdown = (bundle / "timings.md").read_text(encoding="utf-8")
        for line in ("同模式历史 5 轮（最多保留 5 轮），上轮基线来自上轮 timings.json。",
                     "| **合计** | **660** | **14** | **不可比** |",
                     "| Lv6.Remark.Tests | 6 | 通过 4／其他 2 | 629.72 | 604.00 | 3.97 | 500.00 | -496.03 |",
                     f"| `{THUMB}` | 3 | 1.26 | 1.25 | +0.26 |"):
            with self.subTest(line=line):
                self.assertIn(line, markdown)
        self.assertEqual("test-timings 警告：本轮 Lv6.Remark.Tests.trx 有 1 条结果关联不到 TestMethod，只计入套件累计\n",
                         result.stderr)

    def test_method_board_keeps_top_forty_with_cut_line(self):
        bundle = self.bundle(main=many_methods(45))
        result = self.run_cli(bundle, self.root / "nothing-here")
        self.assertEqual(0, result.returncode, result.stderr)
        methods = json.loads((bundle / "timings.json").read_text(encoding="utf-8"))["rounds"][0]["methods"]
        self.assertEqual(40, len(methods))
        self.assertEqual([f"{THUMB}.Method45", f"{THUMB}.Method6"], [list(methods)[0], list(methods)[-1]])
        self.assertEqual(6.0, json.loads((bundle / "timings.json").read_text(encoding="utf-8"))["rounds"][0]["methodCut"])
        chained = self.bundle("chained", main=many_methods(45))
        result = self.run_cli(chained, bundle)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertIn("上轮只保留累计前 40 条方法，入榜线 6.00 s；不在其中的记为「上轮未入榜」。",
                      (chained / "timings.md").read_text(encoding="utf-8"))
        third = self.bundle("third", main=many_methods(45))
        self.run_cli(third, chained)
        self.assertEqual(3, len(json.loads((third / "timings.json").read_text(encoding="utf-8"))["rounds"]))
        previous = third
        for index in range(4):
            following = self.bundle(f"chain-{index}", main=many_methods(45))
            self.run_cli(following, previous)
            previous = following
        self.assertEqual(5, len(json.loads((previous / "timings.json").read_text(encoding="utf-8"))["rounds"]))

    def test_corrupt_history_only_warns(self):
        good = history_round(1)
        truncated = MAIN_NOW[:-200]
        cases = {
            "huge-number": (history([{**good, "stageTotal": 10 ** 309}]), "无法读取", 2, "legacy-trx"),
            "garbage": ("{not json", "无法读取", 2, "legacy-trx"),
            "nan": ('{"schema": 1, "mode": "full", "rounds": [{"suites": {"Lv6.Remark.Tests": {"wall": NaN, "sum": 1}}}], "stageTotal": NaN}',
                    "无法读取", 2, "legacy-trx"),
            "schema": (history([good], schema=99), "结构不符", 2, "legacy-trx"),
            "no-rounds-key": ('{"schema": 1, "mode": "full"}', "结构不符", 2, "legacy-trx"),
            "empty-rounds": (history([]), "没有可用轮次", 2, "legacy-trx"),
            "all-rounds-bad": (history(["junk", None]), "第 2 轮字段不全", 2, "legacy-trx"),
            "bad-round-among-good": (history(["junk", None, good]), "第 1 轮字段不全", 2, "bundle"),
        }
        for name, (content, message, count, source) in cases.items():
            with self.subTest(name=name):
                previous = self.directory(f"previous-{name}", main=MAIN_OLD, tiff=TIFF_OLD, timings_json=content)
                bundle = self.bundle(f"bundle-{name}")
                result = self.run_cli(bundle, previous)
                self.assertEqual(0, result.returncode, result.stderr)
                self.assertIn("test-timings 警告：", result.stderr)
                self.assertIn(message, result.stderr)
                self.assertIn("test-timings 警告：本轮 Lv6.Remark.Tests.trx 有 1 条结果关联不到 TestMethod", result.stderr)
                rounds = json.loads((bundle / "timings.json").read_text(encoding="utf-8"))["rounds"]
                self.assertEqual(count, len(rounds))
                self.assertEqual(source, rounds[0]["source"])
        previous = self.directory("previous-mode", main=MAIN_OLD, tiff=TIFF_OLD, timings_json=history([good], mode="fast"))
        bundle = self.bundle("bundle-mode")
        result = self.run_cli(bundle, previous)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertIn("test-timings 警告：上轮 timings.json 是 'fast' 模式，与本轮 full 不同，已忽略\n", result.stderr)
        self.assertEqual(1, len(json.loads((bundle / "timings.json").read_text(encoding="utf-8"))["rounds"]))
        self.assertNotIn("旧版 TRX", (bundle / "timings.md").read_text(encoding="utf-8"))
        previous = self.directory("previous-truncated", main=truncated, tiff=TIFF_OLD)
        result = self.run_cli(self.bundle("bundle-truncated"), previous)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertIn(f"test-timings 警告：上轮 {previous / 'Lv6.Remark.Tests.trx'} 不是合法的 XML", result.stderr)
        markdown = (self.root / "bundle-truncated" / "timings.md").read_text(encoding="utf-8")
        self.assertIn("没有上轮数据，不显示增量", markdown)
        self.assertIn("| Lv6.Remark.Tests | 6 | 通过 4／其他 2 | 629.72 | — | 3.97 | — | — |", markdown)

    def test_without_previous_data(self):
        for name, previous, message in (("missing", self.root / "missing", "不存在，本轮不显示增量"),
                                        ("empty", self.directory("empty-previous"), "没有同模式数据，本轮不显示增量")):
            with self.subTest(name=name):
                bundle = self.bundle(f"bundle-{name}")
                result = self.run_cli(bundle, previous)
                self.assertEqual(0, result.returncode, result.stderr)
                self.assertEqual(1, len(json.loads((bundle / "timings.json").read_text(encoding="utf-8"))["rounds"]))
                self.assertEqual(1, result.stderr.count("本轮不显示增量"))
                self.assertIn(f"test-timings 警告：上轮目录 {previous} {message}", result.stderr)
                markdown = (bundle / "timings.md").read_text(encoding="utf-8")
                self.assertIn("同模式历史 1 轮（最多保留 5 轮），没有上轮数据，不显示增量。", markdown)
                self.assertIn(f"| `{THUMB}` | 3 | 1.26 | 1.25 | — |", markdown)
                self.assertIn("| Lv6.Remark.Tests | 6 | 通过 4／其他 2 | 629.72 | — | 3.97 | — | — |", markdown)
                self.assertIn(f"  1. {CODEC} 4.00（—，样本 1）", result.stdout)
                self.assertIn("阶段合计 660.00 s；", result.stdout)
                self.assertNotIn("上轮只保留", markdown)

    def test_usage_and_evidence_errors_exit_two(self):
        bundle = self.bundle()
        previous = self.directory("previous", main=MAIN_OLD, tiff=TIFF_OLD)
        broken = self.bundle("broken")
        (broken / "Lv6.Remark.Tests.trx").write_bytes(MAIN_NOW[:-300].encode("utf-8"))
        cases = {
            "no-args": ([], "用法"),
            "two-args": ([str(bundle), str(previous)], "用法"),
            "bad-mode": ([str(bundle), str(previous), "quick"], "用法"),
            "bundle-missing": ([str(self.root / "nowhere"), str(previous), "full"], "不存在或不是目录"),
            "trx-missing": ([str(self.directory("no-trx", stages=STAGES)), str(previous), "full"], "Lv6.Remark.Tiff.Tests.trx 无法读取"),
            "trx-truncated": ([str(broken), str(previous), "full"], "不是合法的 XML"),
            "stages-missing": ([str(self.directory("no-stages", main=MAIN_NOW, tiff=TIFF_NOW)), str(previous), "full"], "stages.tsv 无法读取"),
        }
        for name, (args, message) in cases.items():
            with self.subTest(name=name):
                result = subprocess.run([sys.executable, str(SCRIPT), *args], capture_output=True, text=True,
                                        encoding="utf-8")
                self.assertEqual(2, result.returncode, result.stderr)
                self.assertEqual(1, len(result.stderr.splitlines()), result.stderr)
                self.assertIn("test-timings：", result.stderr)
                self.assertIn(message, result.stderr)
                self.assertEqual("", result.stdout)
                for directory in (bundle, previous):
                    self.assertFalse((directory / "timings.json").exists())

    def test_malformed_stage_lines_only_warn(self):
        stages = "\ufeff" + "audit-build\t12\nbad line\nformat\tten\nboundaries\t1\r\naudit-build\t7\n\n"
        bundle = self.bundle(stages=stages)
        result = self.run_cli(bundle, self.root / "nothing")
        self.assertEqual(0, result.returncode, result.stderr)
        current = json.loads((bundle / "timings.json").read_text(encoding="utf-8"))["rounds"][0]
        self.assertEqual({"audit-build": 7, "boundaries": 1}, current["stages"])
        self.assertEqual(8, current["stageTotal"])
        self.assertEqual([
            "test-timings 警告：stages.tsv 第 2 行不是\"阶段名<TAB>整数秒\"，已跳过：'bad line'",
            "test-timings 警告：stages.tsv 第 3 行不是\"阶段名<TAB>整数秒\"，已跳过：'format\\tten'",
            "test-timings 警告：stages.tsv 第 5 行阶段 audit-build 重复，取后者",
            "test-timings 警告：本轮 Lv6.Remark.Tests.trx 有 1 条结果关联不到 TestMethod，只计入套件累计",
            "test-timings 警告：上轮目录 " + str(self.root / "nothing") + " 不存在，本轮不显示增量",
        ], result.stderr.splitlines())
        empty = self.bundle("empty-stages", stages="")
        result = self.run_cli(empty, self.root / "nothing")
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertIsNone(json.loads((empty / "timings.json").read_text(encoding="utf-8"))["rounds"][0]["stageTotal"])
        self.assertIn("本轮没有阶段耗时。", (empty / "timings.md").read_text(encoding="utf-8"))
        self.assertIn("阶段合计 — s；", result.stdout)

    def test_incomplete_history_falls_back_or_is_discarded(self):
        empty = trx(TIMES_OLD, [], [])
        cases = (MAIN_OLD.replace('outcome="Completed"', 'outcome="Failed"'),
                 MAIN_OLD.replace('total="3"', 'total="7"'), empty, NONE)
        for index, main in enumerate(cases):
            with self.subTest(index=index):
                previous = self.directory(f"incomplete-{index}", main=main, tiff=TIFF_OLD)
                bundle = self.bundle(f"current-{index}")
                result = self.run_cli(bundle, previous)
                self.assertEqual(0, result.returncode, result.stderr)
                self.assertEqual(1, len(json.loads((bundle / "timings.json").read_text())["rounds"]))
        for index, suites in enumerate(({}, {"Lv6.Remark.Tests": {"n": 1, "sum": 1}})):
            broken = history_round(1)
            broken["suites"] = suites
            previous = self.directory(f"json-{index}", main=MAIN_OLD, tiff=TIFF_OLD,
                                      timings_json=history([broken]))
            bundle = self.bundle(f"fallback-{index}")
            result = self.run_cli(bundle, previous)
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertEqual("legacy-trx", json.loads((bundle / "timings.json").read_text())["rounds"][0]["source"])

    def test_optional_stages_compare_common_values(self):
        old = history_round(1)
        old["stages"] = {"audit-build": 10, "recommended": 3}
        old["stageTotal"] = 13.5
        previous = self.directory("previous", timings_json=history([old]))
        bundle = self.bundle(stages="audit-build\t12\nverify-package\t4\n")
        result = self.run_cli(bundle, previous)
        self.assertEqual(0, result.returncode, result.stderr)
        markdown = (bundle / "timings.md").read_text()
        self.assertIn("| audit-build | 12 | 10 | +2 |", markdown)
        self.assertIn("| **合计** | **16** | **13** | **不可比** |", markdown)
        self.assertIn("阶段集合不同，合计不可比", result.stdout)

    def test_bundle_cannot_write_previous_directory(self):
        bundle = self.bundle()
        before = snapshot(bundle)
        result = self.run_cli(bundle, bundle)
        self.assertEqual(2, result.returncode)
        self.assertEqual(before, snapshot(bundle))


if __name__ == "__main__":
    unittest.main()
