#!/usr/bin/env python3
"""统一门禁的耗时摘要：阶段耗时、各套件墙钟与逐用例累计，只依赖标准库。

用法：
  test-timings.py <本轮bundle目录> <同模式上轮发布目录> <fast|full>

输入（本轮 bundle）：Lv6.Remark.Tiff.Tests.trx、Lv6.Remark.Tests.trx 与 stages.tsv
（每行"阶段名<TAB>整数秒"，不含发布证据自身）。结果按 testId 关联到
TestDefinitions/UnitTest/TestMethod(className, name)，理论用例按方法聚合；只输出类名与方法名，
不带 testName 里的用例参数，也不带机器名与路径。
输出（只写本轮 bundle，绝不写上轮目录）：timings.json（同模式最多 5 轮扁平摘要，每轮一行）、
timings.md，并在控制台简短打印最慢的前 5 组；告警走标准错误。

上轮目录有 timings.json 时沿用其中的同模式历史；没有或已损坏（只告警）时读上轮目录里的旧版 TRX
现算一轮作基线；都没有则不显示增量。
退出码：0 已写出（允许告警）；2 参数错误、本轮证据缺失或无法解析、输出无法写入。
本脚本只产出摘要，不参与门禁通过判定。
"""

from datetime import datetime, timezone
import json
import math
import re
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

SUITES = ("Lv6.Remark.Tiff.Tests", "Lv6.Remark.Tests")
MODES = ("fast", "full")
SCHEMA = 1
MAX_ROUNDS = 5
HISTORY_METHODS = 40   # 每轮写入历史的慢方法条数（按累计降序），入榜线记在 methodCut；类全部保留
REPORT_ROWS = 25       # timings.md 列出的最慢类／方法条数
TOP_CONSOLE = 5        # 控制台打印的组数

DURATION = re.compile(r"(?:(\d+)\.)?(\d+):(\d{1,2}):(\d{1,2})(?:\.(\d+))?$")


class EvidenceError(Exception):
    """证据缺失或无法解析。"""


# ---------------------------------------------------------------------------
# 解析
# ---------------------------------------------------------------------------

def parse_duration(text):
    """TRX 的 TimeSpan（如 00:00:00.0083582，可带天数 1.02:03:04.5）转秒；无法解析返回 None。"""
    match = DURATION.match(text or "")
    if not match:
        return None
    days, hours, minutes, seconds, fraction = match.groups()
    value = int(days or 0) * 86400 + int(hours) * 3600 + int(minutes) * 60 + int(seconds)
    return value + float("0." + fraction) if fraction else float(value)


def parse_time(text):
    """将 ISO 时间戳按偏移转换为 UTC；无偏移时按 UTC 处理。"""
    # fromisoformat 还接受纯日期和紧凑日期；TRX 必须包含完整的日期与时间。
    if not re.match(r"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}", text or ""):
        return None
    try:
        value = datetime.fromisoformat(text.replace("Z", "+00:00"))
        if value.tzinfo is None:
            value = value.replace(tzinfo=timezone.utc)
        return value.timestamp()
    except (ValueError, OverflowError, OSError):
        return None


def local(tag):
    """去掉命名空间后的标签名，带与不带 TeamTest 命名空间的 TRX 都能读。"""
    return tag.rsplit("}", 1)[-1]


def parse_trx(path):
    """解析一个 TRX，返回套件摘要。

    用例累计 sum 是全部 UnitTestResult 的 duration 之和（并行执行时可以大于墙钟）；墙钟 wall 取 Times 的
    finish − start，含发现、加载与收尾。结果按 testId 关联到 TestDefinitions/UnitTest/TestMethod；
    关联不到的只计入套件累计并计入 unmapped。classes 按类、methods 按"类.方法"聚合，理论用例并入方法，
    每条为 [次数, 累计秒, 最慢秒]。文件不存在或不是合法 XML 抛 EvidenceError。
    """
    results, definitions, times, counters, outcome = [], {}, {}, None, None
    try:
        for _, node in ET.iterparse(path, events=("end",)):
            name = local(node.tag)
            if name == "UnitTestResult":
                results.append((node.get("testId"), parse_duration(node.get("duration")), node.get("outcome") or ""))
                node.clear()
            elif name == "UnitTest":
                method = next((child for child in node if local(child.tag) == "TestMethod"), None)
                if method is not None:
                    # 正常情况下 TestMethod 的 name 就是不带参数的方法名；万一带了参数，截到 "(" 之前，不外泄。
                    definitions[node.get("id")] = (method.get("className"), (method.get("name") or "").partition("(")[0])
                node.clear()
            elif name == "Times":
                times = dict(node.attrib)
            elif name == "Counters":
                counters = dict(node.attrib)
            elif name == "ResultSummary":
                outcome = node.get("outcome")
    except OSError as error:
        raise EvidenceError(f"{path} 无法读取：{error}") from None
    except ET.ParseError as error:
        raise EvidenceError(f"{path} 不是合法的 XML：{error}") from None

    suite = {"wall": None, "finish": times.get("finish"), "sum": 0.0, "n": len(results), "max": 0.0,
             "unmapped": 0, "badDurations": 0, "outcomes": {}, "countersTotal": None, "completed": outcome == "Completed",
             "classes": {}, "methods": {}}
    for test_id, duration, result_outcome in results:
        seconds = duration or 0.0
        suite["sum"] += seconds
        suite["max"] = max(suite["max"], seconds)
        suite["badDurations"] += duration is None
        suite["outcomes"][result_outcome] = suite["outcomes"].get(result_outcome, 0) + 1
        class_name, method = definitions.get(test_id, (None, ""))
        if not class_name or not method:
            suite["unmapped"] += 1
            continue
        for key, group in ((class_name, suite["classes"]), (f"{class_name}.{method}", suite["methods"])):
            entry = group.setdefault(key, [0, 0.0, 0.0])
            entry[0] += 1
            entry[1] += seconds
            entry[2] = max(entry[2], seconds)
    start, finish = parse_time(times.get("start")), parse_time(times.get("finish"))
    suite["wall"] = finish - start if start is not None and finish is not None else None
    total = counters.get("total", "") if counters else ""
    suite["countersTotal"] = int(total) if total.isdigit() else None
    return suite


def parse_stages(path):
    """stages.tsv：每行"阶段名<TAB>整数秒"。坏行只告警跳过，重名取后者；文件无法读取抛 EvidenceError。"""
    try:
        text = path.read_text(encoding="utf-8-sig")
    except OSError as error:
        raise EvidenceError(f"{path} 无法读取：{error}") from None
    stages, warnings = {}, []
    for number, line in enumerate(text.split("\n"), 1):
        line = line.rstrip("\r")
        if not line:
            continue
        name, tab, seconds = line.partition("\t")
        if not tab or not name.strip() or not seconds.isdecimal():
            warnings.append(f"{path.name} 第 {number} 行不是\"阶段名<TAB>整数秒\"，已跳过：{line[:80]!r}")
        elif name in stages:
            warnings.append(f"{path.name} 第 {number} 行阶段 {name} 重复，取后者")
            stages[name] = int(seconds)
        else:
            stages[name] = int(seconds)
    return stages, warnings


# ---------------------------------------------------------------------------
# 汇总
# ---------------------------------------------------------------------------

def r3(value):
    """秒数保留 3 位小数写入 JSON；None 原样返回（JSON 里为 null）。"""
    return None if value is None else round(value, 3)


def ranked(groups, limit=None):
    """聚合按累计降序（同累计按名字）排成 JSON 对象，最多保留 limit 条；返回 (对象, 入榜线)。

    入榜线是保留的最后一条的累计，不足 limit 条时为 None。
    """
    ordered = sorted(groups.items(), key=lambda item: (-item[1][1], item[0]))[:limit]
    cut = ordered[-1][1][1] if limit and len(groups) > limit else None
    rows = {name: {"n": entry[0], "sum": r3(entry[1]), "max": r3(entry[2])} for name, entry in ordered}
    return rows, r3(cut)


def build_round(directory, stages, source, warnings, strict, label):
    """把目录里两个套件的 TRX 汇成一轮；strict 时证据缺失或损坏抛 EvidenceError，否则告警跳过。

    一个套件都没读到返回 None。方法只保留累计前 HISTORY_METHODS 条，入榜线记在 methodCut。
    """
    suites, classes, methods = {}, {}, {}
    complete = True
    for name in SUITES:
        path = directory / f"{name}.trx"
        try:
            parsed = parse_trx(path)
        except EvidenceError as error:
            if strict:
                raise
            warnings.append(f"{label} {error}，已跳过")
            complete = False
            continue
        if not parsed["completed"] or parsed["n"] == 0 or parsed["countersTotal"] != parsed["n"]:
            complete = False
        for condition, message in (
            (parsed["countersTotal"] not in (None, parsed["n"]),
             f"结果数 {parsed['n']} 与 Counters.total {parsed['countersTotal']} 不一致，TRX 可能不完整"),
            (not parsed["completed"], "没有正常结束（ResultSummary outcome 不是 Completed），耗时只代表已跑完的部分"),
            (parsed["unmapped"], f"有 {parsed['unmapped']} 条结果关联不到 TestMethod，只计入套件累计"),
            (parsed["badDurations"], f"有 {parsed['badDurations']} 条结果没有可解析的 duration，按 0 秒计"),
            (parsed["wall"] is None, "缺少可解析的 Times，墙钟未知"),
        ):
            if condition:
                warnings.append(f"{label} {path.name} {message}")
        suites[name] = {"wall": r3(parsed["wall"]), "finish": parsed["finish"], "n": parsed["n"], "sum": r3(parsed["sum"]),
                        "max": r3(parsed["max"]), "outcomes": parsed["outcomes"]}
        for key, merged in (("classes", classes), ("methods", methods)):
            for group, entry in parsed[key].items():
                target = merged.setdefault(group, [0, 0.0, 0.0])
                target[0] += entry[0]
                target[1] += entry[1]
                target[2] = max(target[2], entry[2])
    if not suites or (not strict and not complete):
        if suites and not strict:
            warnings.append(f"{label} TRX 证据不完整，已丢弃整轮")
        return None
    finishes = [suite["finish"] for suite in suites.values() if suite["finish"]]
    class_rows, _ = ranked(classes)
    method_rows, method_cut = ranked(methods, HISTORY_METHODS)
    return {"source": source, "finishedAt": max(finishes, key=lambda text: parse_time(text) or 0) if finishes else None,
            "stages": stages, "stageTotal": sum(stages.values()) if stages else None,
            "suites": suites, "classes": class_rows, "methods": method_rows, "methodCut": method_cut}


# ---------------------------------------------------------------------------
# 上轮历史
# ---------------------------------------------------------------------------

def reject_constant(value):
    raise ValueError(f"非有限数 {value}")


def numeric(value):
    """JSON 数值转 float；布尔、非有限数与非数字返回 None。"""
    if isinstance(value, bool) or not isinstance(value, (int, float)) or not math.isfinite(value):
        return None
    return float(value)


def clean_groups(mapping, *extra):
    """校验 {名字: {n, sum, max[, extra...]}}：sum 必须是有限数，其余可缺（记为 None）。"""
    clean = {}
    for name, item in mapping.items() if isinstance(mapping, dict) else ():
        total = numeric(item.get("sum")) if isinstance(item, dict) else None
        if isinstance(name, str) and total is not None:
            clean[name] = {"n": numeric(item.get("n")), "sum": total, "max": numeric(item.get("max")),
                           **{key: numeric(item.get(key)) for key in extra}}
    return clean


def clean_round(raw):
    """从历史 JSON 取出一轮的已知字段并校验类型；结构不符返回 None。"""
    if not isinstance(raw, dict) or not isinstance(raw.get("suites"), dict):
        return None
    stages = raw.get("stages") if isinstance(raw.get("stages"), dict) else {}
    total = numeric(raw.get("stageTotal"))
    suites = clean_groups(raw["suites"], "wall")
    if any(name not in suites or suites[name]["n"] is None or suites[name]["n"] <= 0 for name in SUITES):
        return None
    for name, suite in suites.items():
        outcomes = raw["suites"][name].get("outcomes")
        suite["outcomes"] = {key: count for key, count in outcomes.items()
                             if isinstance(key, str) and isinstance(count, int) and not isinstance(count, bool)} \
            if isinstance(outcomes, dict) else {}
    return {"source": raw["source"] if isinstance(raw.get("source"), str) else "history",
            "finishedAt": raw["finishedAt"] if isinstance(raw.get("finishedAt"), str) else None,
            "stages": {name: int(value) for name, value in stages.items() if isinstance(name, str) and numeric(value) is not None},
            "stageTotal": int(total) if total is not None else None,
            "suites": suites, "classes": clean_groups(raw.get("classes")), "methods": clean_groups(raw.get("methods")),
            "methodCut": numeric(raw.get("methodCut"))}


def history_rounds(data, mode, warnings):
    """校验 timings.json 的顶层结构并返回可用的轮次；模式不同返回 None；结构损坏只告警并返回空列表。"""
    if not isinstance(data, dict) or data.get("schema") != SCHEMA or not isinstance(data.get("rounds"), list):
        warnings.append("上轮 timings.json 结构不符（schema 或 rounds），已忽略")
        return []
    if data.get("mode") != mode:
        warnings.append(f"上轮 timings.json 是 {data.get('mode')!r} 模式，与本轮 {mode} 不同，已忽略")
        return None
    rounds = []
    for index, raw in enumerate(data["rounds"], 1):
        clean = clean_round(raw)
        if clean is None:
            warnings.append(f"上轮 timings.json 第 {index} 轮字段不全，已丢弃")
        else:
            rounds.append(clean)
    return rounds


def load_history(previous, mode, warnings):
    """上轮发布目录的同模式历史：优先 timings.json；没有、损坏或没有可用轮次时读旧版 TRX 现算一轮基线。

    只告警不中断。timings.json 是别的模式时直接返回空，也不读该目录的 TRX（那不是同模式的数据）。
    """
    path = previous / "timings.json"
    if not previous.is_dir():
        warnings.append(f"上轮目录 {previous} 不存在，本轮不显示增量")
        return []
    try:
        data = json.loads(path.read_text(encoding="utf-8"), parse_constant=reject_constant)
        rounds = history_rounds(data, mode, warnings)
    except FileNotFoundError:
        pass
    except (OSError, ValueError, OverflowError, RecursionError) as error:
        warnings.append(f"上轮历史 {path} 无法读取，已忽略：{error}")
    else:
        if rounds is None:
            return []
        if rounds:
            return rounds
        warnings.append("上轮 timings.json 没有可用轮次，尝试从 TRX 恢复")
    baseline = build_round(previous, {}, "legacy-trx", warnings, strict=False, label="上轮")
    if not baseline:
        warnings.append(f"上轮目录 {previous} 没有同模式数据，本轮不显示增量")
    return [baseline] if baseline else []


# ---------------------------------------------------------------------------
# 输出
# ---------------------------------------------------------------------------

def fmt(value):
    return "—" if value is None else f"{value:.2f}"


def signed(value):
    return "—" if value is None else f"{value:+.2f}"


def delta(current, previous):
    """与上轮同名记录的累计差；上轮没有这条时为 None。"""
    return current["sum"] - previous["sum"] if previous and previous.get("sum") is not None else None


def samples(current, previous):
    """样本数；与上轮不同时写成 "26→27"。"""
    count = current["n"]
    if previous is None or previous.get("n") is None or previous["n"] == count:
        return str(count)
    return f"{previous['n']}→{count}"


def change_cell(current, before, missing, has_baseline):
    """增量列：上轮有同一条写差值；有上轮数据但没有这一条写 missing；没有上轮数据写 —。"""
    if before:
        return signed(delta(current, before))
    return missing if has_baseline else "—"


def render_json(document):
    """每轮一行、轮内紧凑：历史保持扁平，便于按行比较。"""
    rounds = ",\n  ".join(json.dumps(record, ensure_ascii=False, separators=(",", ":")) for record in document["rounds"])
    return json.dumps({"schema": document["schema"], "mode": document["mode"]}, ensure_ascii=False)[:-1] + f', "rounds": [\n  {rounds}\n]}}\n'


def group_rows(rows, previous, missing):
    lines = ["| 名称 | 样本 | 累计 (s) | 最慢单例 (s) | 较上轮累计 (s) |", "|---|---:|---:|---:|---:|"]
    for name, group in list(rows.items())[:REPORT_ROWS]:
        before = previous.get(name) if previous is not None else None
        lines.append(f"| `{name}` | {samples(group, before)} | {fmt(group['sum'])} | {fmt(group['max'])} | "
                     f"{change_cell(group, before, missing, previous is not None)} |")
    return lines


def method_missing(baseline):
    """上轮没有这个方法时的占位：上轮截断过方法榜记「上轮未入榜」，否则「上轮没有」。"""
    return "上轮未入榜" if baseline and baseline["methodCut"] is not None else "上轮没有"


def render_markdown(document, baseline, warnings):
    rounds = document["rounds"]
    current = rounds[-1]
    if baseline is None:
        origin = "，没有上轮数据，不显示增量"
    else:
        origin = "，上轮基线来自" + ("旧版 TRX（没有阶段耗时）" if baseline["source"] == "legacy-trx" else "上轮 timings.json")
    lines = [
        f"# 门禁耗时摘要（{document['mode']}）",
        "",
        f"本轮完成于 {current['finishedAt'] or '未知时间'}；同模式历史 {len(rounds)} 轮（最多保留 {MAX_ROUNDS} 轮）{origin}。",
        "",
        "墙钟 = TRX `Times` 的 finish − start（含发现、加载与收尾）；用例累计 = 各结果 `duration` 之和（并行执行时大于墙钟）。",
        "",
        "## 历史",
        "",
        "| 轮次 | 来源 | 完成时间 | 阶段合计 (s) | " + " | ".join(f"{name} 墙钟 (s)" for name in SUITES) + " |",
        "|---:|---|---|---:|" + "---:|" * len(SUITES),
    ]
    for index, record in enumerate(rounds, 1):
        walls = " | ".join(fmt(record["suites"].get(name, {}).get("wall")) for name in SUITES)
        lines.append(f"| {index} | {record['source']} | {record['finishedAt'] or '—'} | {fmt(record['stageTotal'])} | {walls} |")

    lines += ["", "## 阶段（stages.tsv，不含发布证据自身）", ""]
    previous_stages = baseline["stages"] if baseline else {}
    if not current["stages"]:
        lines.append("本轮没有阶段耗时。")
    else:
        lines += ["| 阶段 | 本轮 (s) | 上轮 (s) | 增量 (s) |", "|---|---:|---:|---:|"]
        for name, seconds in current["stages"].items():
            before = previous_stages.get(name)
            lines.append(f"| {name} | {seconds} | {before if before is not None else '—'} | {seconds - before:+d} |" if before is not None
                         else f"| {name} | {seconds} | — | — |")
        total, before_total = current["stageTotal"], baseline["stageTotal"] if baseline else None
        comparable = baseline and current["stages"].keys() == previous_stages.keys()
        change = f"{total - before_total:+d}" if comparable and before_total is not None else (
            "不可比" if before_total is not None else "—")
        lines.append(f"| **合计** | **{total}** | **{before_total if before_total is not None else '—'}** | **{change}** |")

    lines += ["", "## 测试套件", "",
              "| 套件 | 用例 | 结果 | 墙钟 (s) | 上轮墙钟 (s) | 用例累计 (s) | 上轮累计 (s) | 累计增量 (s) |",
              "|---|---:|---|---:|---:|---:|---:|---:|"]
    for name, suite in current["suites"].items():
        previous = baseline["suites"].get(name) if baseline else None
        passed = suite["outcomes"].get("Passed", 0)
        lines.append(f"| {name} | {suite['n']} | 通过 {passed}／其他 {suite['n'] - passed} | {fmt(suite['wall'])} | "
                     f"{fmt(previous['wall']) if previous else '—'} | {fmt(suite['sum'])} | "
                     f"{fmt(previous['sum']) if previous else '—'} | {change_cell(suite, previous, '—', baseline is not None)} |")

    lines += ["", "## 最慢的类（按用例累计）", ""]
    lines += group_rows(current["classes"], baseline["classes"] if baseline else None, "新增")

    lines += ["", f"## 最慢的方法（理论用例按方法聚合，显示前 {REPORT_ROWS} 条）", ""]
    if baseline and baseline["methodCut"] is not None:
        lines.append(f"上轮只保留累计前 {HISTORY_METHODS} 条方法，入榜线 {fmt(baseline['methodCut'])} s；"
                     "不在其中的记为「上轮未入榜」。")
        lines.append("")
    lines += group_rows(current["methods"], baseline["methods"] if baseline else None, method_missing(baseline))

    if warnings:
        lines += ["", "## 告警", ""] + [f"- {warning}" for warning in warnings]
    return "\n".join(lines) + "\n"


def print_console(document, baseline):
    current = document["rounds"][-1]
    total, before_total = current["stageTotal"], baseline["stageTotal"] if baseline else None
    stage_change = ""
    if total is not None and before_total is not None:
        stage_change = (f"（较上轮 {total - before_total:+d}）" if current["stages"].keys() == baseline["stages"].keys()
                        else "（阶段集合不同，合计不可比）")
    suites = "；".join(f"{name} 墙钟 {fmt(suite['wall'])} s／用例累计 {fmt(suite['sum'])} s（{suite['n']} 例）"
                       for name, suite in current["suites"].items())
    print(f"门禁耗时（{document['mode']}）：阶段合计 {fmt(total)} s{stage_change}；{suites}")
    for title, key, missing in (("类", "classes", "新增"), ("方法", "methods", method_missing(baseline))):
        previous = baseline[key] if baseline else None
        print(f"最慢的前 {TOP_CONSOLE} 组{title}（累计 s；括号内为较上轮增量与样本数）：")
        for index, (name, group) in enumerate(list(current[key].items())[:TOP_CONSOLE], 1):
            before = previous.get(name) if previous is not None else None
            print(f"  {index}. {name} {fmt(group['sum'])}（{change_cell(group, before, missing, previous is not None)}，"
                  f"样本 {samples(group, before)}）")


def main(argv):
    if len(argv) != 3 or argv[2] not in MODES:
        sys.stderr.write("test-timings：用法：test-timings.py <本轮bundle目录> <同模式上轮发布目录> <fast|full>\n")
        return 2
    bundle, previous, mode = Path(argv[0]), Path(argv[1]), argv[2]
    warnings = []
    try:
        previous_resolved = previous.resolve()
        if bundle.resolve().is_relative_to(previous_resolved) or any(
                (bundle / name).resolve().is_relative_to(previous_resolved)
                for name in ("timings.json", "timings.md")):
            raise EvidenceError("本轮输出不能写入上轮目录")
        if not bundle.is_dir():
            raise EvidenceError(f"本轮 bundle 目录 {bundle} 不存在或不是目录")
        stages, stage_warnings = parse_stages(bundle / "stages.tsv")
        warnings[0:0] = stage_warnings
        current = build_round(bundle, stages, "bundle", warnings, strict=True, label="本轮")
    except EvidenceError as error:
        sys.stderr.write(f"test-timings：{error}\n")
        return 2
    history = load_history(previous, mode, warnings)
    baseline = history[-1] if history else None
    document = {"schema": SCHEMA, "mode": mode, "rounds": history[-(MAX_ROUNDS - 1):] + [current]}
    markdown = render_markdown(document, baseline, warnings)
    try:
        for name, text in (("timings.json", render_json(document)), ("timings.md", markdown)):
            with open(bundle / name, "w", encoding="utf-8", newline="\n") as stream:
                stream.write(text)
    except OSError as error:
        sys.stderr.write(f"test-timings：无法写出：{error}\n")
        return 2
    print_console(document, baseline)
    for warning in warnings:
        sys.stderr.write(f"test-timings 警告：{warning}\n")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
