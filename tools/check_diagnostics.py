#!/usr/bin/env python3
"""Recommended 诊断基线。在线独享编译目录和令牌，离线只读封存的同轮证据。"""
from __future__ import annotations

import argparse
import base64
import hashlib
import json
import os
import re
import shutil
import stat
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET
from collections import Counter
from pathlib import Path
from urllib.parse import unquote, urlsplit

import check_boundaries as boundary
import static_gate_common as gate

BASELINE = "build/diagnostics-baseline.json"
SCHEMA = "lv6-remark.diagnostics-baseline"
VERSION = 6
ALGORITHM = "sha1(project|rule|physical_file|member_part|scope_path|node_tokens|same_callee_ordinal)"
FIELDS = ("project", "rule", "file", "member", "scope", "tokens", "ordinal")
GENERATED_KINDS = {"no", "name", "marked", "header"}
REPORT_OPTIONS = {"Default", "Error", "Warn", "Info", "Hidden", "Suppress"}
Finding = boundary.Finding
GateError = gate.GateError


def typed(value, kind, field):
    if type(value) is not kind:
        raise GateError(f"{field} 应为 {kind.__name__}。")
    return value


def fingerprint(row):
    return gate.sha1_text("\x1f".join(str(row[k]) for k in FIELDS))


def validate_baseline(data):
    what = "诊断基线"
    version = data.get("version") if isinstance(data, dict) else None
    if version not in (5, VERSION):
        raise GateError("诊断基线版本不支持。")
    gate.require_schema(data, SCHEMA, version, what)
    source = typed(data.get("source"), dict, what + ".source")
    for key in ("commit", "recorded_at", "sdk_version", "analysis_mode", "fingerprint"):
        typed(source.get(key), str, what + ".source." + key)
    if source["fingerprint"] != ALGORITHM or source["analysis_mode"] != "Recommended":
        raise GateError("诊断基线指纹算法或分析模式不符。")
    if "suppression_note" in source:
        typed(source["suppression_note"], str, what + ".source.suppression_note")
    if version == 5:
        boundary.validate_suppression_state(data, what)
    else:
        gate.validate_configuration_projection(data.get("analyzer_configs"), data.get("diagnostic_policy"), what)
        boundary.validate_source_suppressions(data, what)
    for section, level in (("diagnostics", "warning"), ("notes", "note")):
        for i, row in enumerate(typed(data.get(section), list, what + "." + section)):
            label = f"{what}.{section}[{i}]"
            typed(row, dict, label)
            for key in (*FIELDS, "level", "line", "column", "message", "generated", "fingerprint"):
                kind = int if key in ("ordinal", "line", "column") else str
                typed(row.get(key), kind, label + "." + key)
            project_scope = row["scope"] == "project" and row["file"] == gate.PROJECTS.get(row["project"])
            valid_position = (row["line"] == row["column"] == 0 if project_scope else min(row["line"], row["column"]) > 0)
            if (row["project"] not in gate.PROJECTS or row["level"] != level or row["ordinal"] < 0
                    or not valid_position or row["generated"] not in GENERATED_KINDS or row["fingerprint"] != fingerprint(row)):
                raise GateError(f"{label} 的指纹、级别或位置无效。")
    overrides = typed(data.get("rule_overrides"), dict, what + ".rule_overrides")
    if set(overrides) != set(gate.PROJECTS):
        raise GateError("诊断基线的规则覆盖缺少已登记工程或含未知工程。")
    for name, values in overrides.items():
        for value in typed(values, list, f"{what}.{name}.rule_overrides"):
            typed(value, str, what + ".rule_overrides[]")
    effective = typed(data.get("effective_options"), dict, what + ".effective_options")
    if set(effective) != set(gate.PROJECTS):
        raise GateError("诊断基线缺少已登记工程的有效编译器选项或含未知工程。")
    for name, options in effective.items():
        label = f"{what}.effective_options.{name}"
        typed(options, dict, label)
        general = typed(options.get("general"), str, label + ".general")
        specific = typed(options.get("specific"), dict, label + ".specific")
        if general not in REPORT_OPTIONS or any(not rule or typed(v, str, label + "." + rule) not in REPORT_OPTIONS for rule, v in specific.items()):
            raise GateError(f"{label} 的诊断级别无效。")
    return data


def load_baseline(path, recover):
    try:
        return validate_baseline(gate.read_json(path, "诊断基线"))
    except GateError:
        if not recover:
            raise
        gate.say("  显式恢复诊断基线，构建和准入通过后才替换文件。")
        return None


def committed(repo, path):
    relative = gate.rel_path(repo, path)
    if Path(relative).is_absolute() or not (repo / ".git").exists():
        return {}
    result = subprocess.run(["git", "show", "HEAD:" + relative], cwd=repo, capture_output=True)
    if result.returncode:
        return {}
    try:
        return validate_baseline(json.loads(result.stdout))
    except (ValueError, GateError):
        return {}


def atomic_write(path, data):
    path.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.NamedTemporaryFile(dir=path.parent, prefix="." + path.name + ".", delete=False) as out:
        temp = Path(out.name)
    try:
        gate.write_json(temp, data)
        mode = stat.S_IMODE(path.stat().st_mode) if path.exists() else 0o644
        os.chmod(temp, mode)
        os.replace(temp, path)
    finally:
        temp.unlink(missing_ok=True)


def effective_policy(name, manifest, hb, findings):
    expected = {"AnalysisMode": "recommended", "EnforceCodeStyleInBuild": "true", "TreatWarningsAsErrors": "false"}
    props = manifest["properties"]
    for key, value in expected.items():
        actual = typed(props.get(key), str, name + "." + key)
        if actual.lower() != value:
            findings.append(Finding(boundary.HARD, "编译策略", f"{name} {key}={actual}，本轮要求 {value}"))
    specific = {}
    for opt in gate.heartbeat_json_list(hb, "diagnostic_options", name):
        typed(opt, dict, "编译器有效选项")
        rule, value = typed(opt.get("id"), str, "选项规则"), typed(opt.get("value"), str, "规则处置")
        if rule in specific:
            raise GateError(f"{name} 的有效编译器选项 {rule} 重复。")
        specific[rule] = value
        if rule.upper().startswith("LV6"):
            findings.append(Finding(boundary.HARD, "编译策略", f"{name} 禁止覆盖 {rule}={value}"))
    general = typed(hb.get("general_diagnostic_option"), str, "有效全局诊断级别")
    if general != "Default":
        findings.append(Finding(boundary.HARD, "编译策略", f"{name} 实际全局诊断级别 {general}"))
    return {"general": general, "specific": specific}


def config_observation(repo, audit, manifests, tool, findings, context):
    """共用第九轮观察器验证同一轮六工程的编译配置。"""
    return boundary.observe_compiler_inputs(repo, audit, manifests, tool, findings, context=context)


def rule_overrides(name, run, findings):
    observed = set()
    for invocation in typed(run.get("invocations"), list, "SARIF invocations"):
        typed(invocation, dict, "SARIF invocation")
        for row in typed(invocation.get("ruleConfigurationOverrides", []), list, "SARIF 规则选项"):
            rule = typed(row["descriptor"]["id"], str, "规则编号")
            config = typed(row["configuration"], dict, "规则配置")
            level = typed(config.get("level", "default"), str, "规则级别")
            enabled = typed(config.get("enabled", True), bool, "规则启用状态")
            observed.add(f"{rule}={level}" if enabled else f"{rule}=disabled:{level}")
            if rule.upper().startswith("LV6"):
                findings.append(Finding(boundary.HARD, "规则覆盖", f"{name} 禁止覆盖 {rule}"))
    return sorted(observed)


def source_path(uri):
    parsed = urlsplit(uri)
    if parsed.scheme not in ("", "file") or parsed.netloc:
        raise GateError(f"无法定位 SARIF 源文件 {uri!r}。")
    return unquote(parsed.path)


class DiagnosticResults:
    def __init__(self, repo, manifests, nonce, findings, online):
        self.repo = repo
        self.manifests = manifests
        self.findings = findings
        self.online = online
        self.rows = []
        self.overrides = {}
        self.effective_options = {}
        self.suppressions = []
        self.other_sites = []
        self.xml = ET.Element("fingerprints", nonce=nonce)

    def collect(self, name, run, hb, files):
        manifest = self.manifests[name]
        if run.get("columnKind") != "utf16CodeUnits":
            raise GateError(f"{name} 的 SARIF 列编码与 C# 源码坐标不符。")
        self.effective_options[name] = effective_policy(name, manifest, hb, self.findings)
        self.overrides[name] = rule_overrides(name, run, self.findings)
        project = manifest["project"]
        xml = ET.SubElement(self.xml, "project", name=name, defines=project["define_constants"], language=project["lang_version"])
        sources = {gate.manifest_item_path(self.repo, item) for item in manifest["items"]["Compile"]}
        additional = {gate.manifest_item_path(self.repo, item) for item in manifest["items"]["AdditionalFiles"]}
        mappings = []
        for path, fact in files.items():
            if path in sources and (fact["generated_by_config"] == "true" or fact["generated"] == "marked") and not boundary._is_obj_or_bin(path) and not Path(path).is_absolute():
                self.suppressions.append(dict(project=name, file=path, line=1, kind="editorconfig_generated_code",
                                              codes="", detail="", scope="file"))
            for mapping in gate.heartbeat_json_list(fact, "line_mappings", name):
                mappings.append((mapping, path))
        documents = {}
        for row in run["results"]:
            rule = typed(row["ruleId"], str, "SARIF ruleId")
            suppressed = typed(row.get("suppressions", []), list, "SARIF suppressions")
            if rule in (gate.HEARTBEAT_ID, gate.FACT_ID):
                if suppressed:
                    self.findings.append(Finding(boundary.HARD, "源码抑制", f"{name} 禁止抑制 {rule}"))
                continue
            level = typed(row["level"], str, "SARIF level")
            message = typed(row["message"]["text"], str, "SARIF message")
            if level not in ("warning", "note"):
                self.findings.append(Finding(boundary.HARD, "诊断", f"{name} {level} {rule} {message}"))
                continue
            kinds = sorted({typed(s.get("properties", {}).get("suppressionType", s.get("kind")), str, "SARIF 抑制种类") for s in suppressed})
            result = dict(project=name, rule=rule, level=level, message=message, suppressed=kinds)
            index = len(self.rows)
            if not row.get("locations"):
                path = project["path"]
                self.rows.append(dict(result, candidates={path}, generated={path: "no"}))
                self.other_sites.append(dict(index=index, file=path, line=0, column=0, member=name,
                    scope="project", tokens=gate.normalize_diag_text(message), ordinal=0))
                continue
            location = row["locations"][0]["physicalLocation"]
            mapped = source_path(typed(location["artifactLocation"]["uri"], str, "SARIF uri"))
            line = typed(location["region"]["startLine"], int, "SARIF 行")
            column = typed(location["region"]["startColumn"], int, "SARIF 列")
            if min(line, column) < 1:
                raise GateError(f"{name} {rule} 的 SARIF 源码坐标无效。")
            direct = gate.rel_path(self.repo, mapped)
            candidates = {direct} if direct in files else set()
            for mapping, path in mappings:
                target = mapping["path"] or str(self.repo / path)
                if (mapped == target or (not os.path.isabs(target) and mapped.endswith("/" + target))) and mapping["start"] <= line <= mapping["end"]:
                    candidates.add(path)
            if not candidates:
                if direct in additional:
                    self.rows.append(dict(result, candidates={direct}, generated={direct: "no"}))
                    if self.online:
                        self.other_sites.append(self.additional_site(index, direct, location["region"]))
                    continue
                raise GateError(f"{name} {rule} 无法定位真实 Compile 文件：{mapped}:{line}:{column}")
            self.rows.append(dict(result, candidates=candidates, generated={p: files[p]["generated"] for p in candidates}))
            if not self.online:
                continue
            for path in sorted(candidates):
                if path not in documents:
                    file = ET.SubElement(xml, "file", path=str(self.repo / path), relative=path, sha256=files[path]["sha256"])
                    ET.SubElement(file, "source").text = base64.b64encode((self.repo / path).read_bytes()).decode("ascii")
                    for part in gate.heartbeat_json_list(files[path], "partial_members", name):
                        ET.SubElement(file, "partial", position=str(part["position"]), identity=part["identity"])
                    documents[path] = file
                ET.SubElement(documents[path], "hit", index=str(index), line=str(line), column=str(column),
                              mapped=mapped, direct=str(path == direct).lower())

    def additional_site(self, index, path, region):
        """非 C# AdditionalFile 使用 SARIF 标出的 UTF-16 文本区段和前序相同区段数。"""
        raw = (self.repo / path).read_bytes()
        encoding = "utf-16" if raw.startswith((b"\xff\xfe", b"\xfe\xff")) else "utf-8-sig"
        source = raw.decode(encoding).replace("\r\n", "\n").replace("\r", "\n")
        lines = source.split("\n")
        def offset(line, column):
            if not 1 <= line <= len(lines) or column < 1:
                raise GateError(f"附加文件 {path} 的 SARIF 坐标越界。")
            encoded = lines[line - 1].encode("utf-16-le")
            if 2 * (column - 1) > len(encoded):
                raise GateError(f"附加文件 {path} 的 SARIF 列越界。")
            prefix = encoded[:2 * (column - 1)].decode("utf-16-le")
            return sum(len(s) + 1 for s in lines[:line - 1]) + len(prefix)
        line, column = region["startLine"], region["startColumn"]
        start = offset(line, column)
        end = offset(region["endLine"], region["endColumn"]) if "endLine" in region and "endColumn" in region else start
        if end < start:
            raise GateError(f"附加文件 {path} 的 SARIF 终点早于起点。")
        tokens = source[start:end] or lines[line - 1].strip()
        return dict(index=index, file=path, line=line, column=column, member=path, scope="AdditionalFile",
                    tokens=tokens, ordinal=source[:start].count(tokens) if tokens else 0, sha256=hashlib.sha256(raw).hexdigest())

    def resolve(self, audit, meta, dotnet):
        path = audit / "fingerprints.json"
        if dotnet is not None:
            request = audit / ".fingerprint-input.xml"
            ET.ElementTree(self.xml).write(request, encoding="utf-8")
            try:
                code, output = gate.run_command([
                    dotnet, "msbuild", str(self.repo / gate.AUDIT_TARGETS), "-t:Lv6DiagnosticFingerprints",
                    f"-p:Lv6FingerprintRequest={request}", f"-p:Lv6FingerprintOutput={path}",
                    f"-p:Lv6FingerprintAssembly={self.repo / gate.RECOMMENDED_TOOL}", *gate.BUILD_ARGUMENTS,
                ], self.repo, echo=False, log=audit / "fingerprints.txt")
                if code:
                    gate.raise_build_failure(output, code, "诊断指纹定位")
            finally:
                request.unlink(missing_ok=True)
        if dotnet is not None and self.other_sites:
            data = gate.read_json(path, "诊断指纹证据")
            data["sites"].extend(self.other_sites)
            gate.write_json(path, data)
        data, digest = gate.read_hashed_json(path, "诊断指纹证据")
        if data["nonce"] != meta["nonce"]:
            raise GateError("指纹证据令牌不符。")
        if dotnet is None and digest != gate.require_sha256(meta.get("fingerprints_sha256"), "指纹摘要"):
            raise GateError("封存的指纹证据与本轮摘要不符。", gate.EXIT_DRIFT)
        sites = {}
        for site in typed(data["sites"], list, "指纹位置"):
            index = typed(site["index"], int, "指纹序号")
            if index in sites or not 0 <= index < len(self.rows):
                raise GateError("SARIF 位置有重复或歧义。")
            sites[index] = site
        warnings, notes = [], []
        for index, row in enumerate(self.rows):
            if index not in sites:
                raise GateError(f"无法逆映射第 {index + 1} 条 SARIF 诊断 {row['rule']}。")
            site = sites[index]
            if site["file"] not in row["candidates"]:
                raise GateError("指纹索引与本轮 SARIF 的物理文件不符。")
            if site["scope"] == "AdditionalFile" and gate.sha256_file(self.repo / site["file"]) != gate.require_sha256(site.get("sha256"), "附加文件摘要"):
                raise GateError(f"附加文件 {site['file']} 与封存的诊断位置不符。")
            entry = {k: row[k] for k in ("project", "rule", "level", "message")}
            entry.update({k: site[k] for k in ("file", "line", "column", "member", "scope", "tokens", "ordinal")})
            entry["generated"] = row["generated"][entry["file"]]
            entry["fingerprint"] = fingerprint(entry)
            if row["suppressed"]:
                for kind in row["suppressed"]:
                    self.suppressions.append(dict(project=entry["project"], file=entry["file"], line=entry["line"],
                        kind="sarif_suppressed", codes=entry["rule"], detail=f"{kind}/{entry['generated']}", scope=entry["fingerprint"]))
            else:
                (warnings if row["level"] == "warning" else notes).append(entry)
        if dotnet is not None:
            meta["fingerprints_sha256"] = digest
            gate.write_json(audit / "build.json", meta)
        order = lambda row: (row["project"], row["file"], row["line"], row["column"], row["rule"], row["fingerprint"])
        return sorted(warnings, key=order), sorted(notes, key=order)


def compare(old, current, findings):
    for section in ("diagnostics", "notes"):
        before, after = old[section], current[section]
        for level, rows, other in ((boundary.NEW, after, before), (boundary.STALE, before, after)):
            counts = Counter((r["fingerprint"], r["generated"]) for r in other)
            for row in rows:
                key = (row["fingerprint"], row["generated"])
                if counts[key]:
                    counts[key] -= 1
                else:
                    findings.append(Finding(level, section, f"{row['project']} {row['file']}:{row['line']} {row['rule']} {row['message']}"))
    for name, overrides in current["rule_overrides"].items():
        previous = set(old["rule_overrides"][name])
        for value in sorted(previous ^ set(overrides)):
            findings.append(Finding(boundary.CHANGED, boundary._GUARDED_CONFIG, f"{name} SARIF 规则覆盖 {value}"))
    for name, options in current["effective_options"].items():
        previous = old["effective_options"][name]
        if previous["general"] != options["general"]:
            findings.append(Finding(boundary.CHANGED, boundary._GUARDED_CONFIG,
                f"{name} 实际编译器全局诊断级别 {previous['general']} → {options['general']}"))
        for rule in sorted(options["specific"].keys() | previous["specific"].keys()):
            before, after = previous["specific"].get(rule), options["specific"].get(rule)
            if before != after:
                findings.append(Finding(boundary.CHANGED, boundary._GUARDED_CONFIG,
                    f"{name} 实际编译器选项 {rule} {before} → {after}（NoWarn / WarningsAsErrors 等）"))


def observe(repo, audit, meta, nonce, output, dotnet, findings):
    if gate.BuildContext.from_meta(meta).mode != "recommended" or meta["nonce"] != nonce:
        raise GateError("诊断门禁需要同一令牌的 Recommended 审计归档。")
    manifests, tool, extra = gate.load_receipts(audit, nonce, meta)
    for name in set(extra) | set(gate.check_build_log_markers(output, nonce)):
        findings.append(Finding(boundary.HARD, "工程登记", f"额外审计工程 {name}"))
    for name, manifest in {**manifests, gate.TOOL_NAME: tool}.items():
        project = manifest["project"]
        props = manifest["properties"]
        for key, forbidden in (("RunAnalyzers", "false"), ("RunAnalyzersDuringBuild", "false"), ("SkipAnalyzers", "true")):
            if typed(props.get(key), str, f"{name}.{key}").lower() == forbidden:
                raise GateError(f"{name} 禁止显式关闭分析器 {key}={forbidden}", gate.EXIT_DRIFT)
        for field, kind in (("intermediate_output_path", "obj"), ("compile_output_assembly", "obj"), ("output_assembly", "bin")):
            if not (repo / project[field]).resolve().is_relative_to((repo / gate.RECOMMENDED_ROOT / kind / name).resolve()):
                raise GateError(f"{name} 的 {field} 不在 Recommended 独立输出根。")
    configuration = config_observation(repo, audit, manifests, tool, findings, gate.BuildContext.from_meta(meta))
    configs, policy = boundary.analyzer_config_state(configuration)
    results = DiagnosticResults(repo, manifests, nonce, findings, online=dotnet is not None)
    facts = boundary.read_audit_facts(repo, audit, manifests, nonce, findings, on_sarif=results.collect)
    warnings, notes = results.resolve(audit, meta, dotnet)
    source = dict(commit=gate.git_head(repo), sdk_version=manifests[gate.LAYERED_PROJECT]["project"]["sdk_version"],
                  recorded_at=gate.utc_now(), analysis_mode="Recommended", fingerprint=ALGORITHM)
    suppressions = sorted(facts["source_suppressions"] + results.suppressions,
                          key=lambda r: (r["project"], r["file"], r["line"], r["kind"], r["codes"], r["scope"]))
    return validate_baseline(dict(schema=SCHEMA, version=VERSION, source=source, analyzer_configs=configs, diagnostic_policy=policy,
        source_suppressions=suppressions, rule_overrides=results.overrides, effective_options=results.effective_options,
        diagnostics=warnings, notes=notes))


def approve_write(repo, prior, current, findings, force, note):
    guarded = any(f.category == boundary._GUARDED_CONFIG or
                  (f.category == boundary._SOURCE_SUPPRESSION and f.level == boundary.NEW) for f in findings)
    if note is not None:
        # 决策索引行与没有标题的占位行不能批准抑制。
        decision = note.strip().partition(":")[0]
        if not boundary.registered_decision(repo, note) or not re.search(
                rf"^## {re.escape(decision)}[ \t]+\S", (repo / "DECISIONS.md").read_text(encoding="utf-8"), re.M):
            findings.append(Finding(boundary.HARD, "抑制准入", '--note 须为已登记决策的 "Dxxx: 原因"。'))
    if guarded and not (force and note):
        findings.append(Finding(boundary.HARD, "抑制准入", '受管配置或源码抑制变化须带 --force 和 --note "Dxxx: 原因"。'))
    if reason := note or prior.get("source", {}).get("suppression_note"):
        current["source"]["suppression_note"] = reason


def run(repo, path, args):
    if args.audit_dir and args.write_baseline:
        raise GateError("离线复核不能写基线。")
    boundary.reject_response_files(repo)
    baseline = load_baseline(path, args.force and args.write_baseline)
    prior = baseline if baseline is not None else committed(repo, path)
    audit = Path(args.audit_dir or args.results_dir).resolve() if args.audit_dir or args.results_dir else gate.new_audit_dir(repo)
    if args.results_dir:
        audit.mkdir(parents=True, exist_ok=True)
        if any(audit.iterdir()):
            raise GateError(f"本轮证据目录非空：{audit}")
    try:
        if args.audit_dir:
            meta, code, output = gate.load_build_meta(audit)
            nonce, dotnet = meta["nonce"], None
        else:
            nonce, dotnet = gate.new_token(), args.dotnet or gate.find_dotnet()
            gate.say("  Recommended 审计构建，独立还原、编译输出和本轮令牌。")
            code, output, meta = gate.run_recommended_build(repo, dotnet, audit, nonce)
        if code != 0:
            disabled = re.search(r"^\s*lv6-audit disabled: " + re.escape(nonce) + r" (.+)$", output, re.M)
            if disabled:
                raise GateError(disabled[1], gate.EXIT_DRIFT)
            gate.raise_build_failure(output, code, "Recommended 构建", nonce)
        findings = []
        current = observe(repo, audit, meta, nonce, output, dotnet, findings)
        boundary.compare_source_suppressions(prior, current, findings)
        if prior.get("version") == VERSION:
            for subject, message in gate.CompilerConfiguration(
                    current["analyzer_configs"], current["diagnostic_policy"], {}, [], {}, {}
            ).differences(prior.get("analyzer_configs", {}), prior.get("diagnostic_policy", {})):
                findings.append(Finding(boundary.CHANGED, boundary._GUARDED_CONFIG, message, subject))
        if baseline is not None:
            if baseline["source"]["sdk_version"] != current["source"]["sdk_version"]:
                gate.say(f"  SDK 元信息 {baseline['source']['sdk_version']} → {current['source']['sdk_version']}")
            compare(baseline, current, findings)
        if prior.get("version") == 5:
            if not (args.write_baseline and args.force and args.note and args.note.startswith("D130:")):
                raise GateError("诊断基线 v5 迁移须显式指定 --write-baseline --force --note D130。")
        if args.write_baseline:
            approve_write(repo, prior, current, findings, args.force, args.note)
        boundary.print_findings(findings, "差异")
        if args.write_baseline:
            if any(f.level == boundary.HARD or (not args.force and f.level in (boundary.NEW, boundary.CHANGED)) for f in findings):
                gate.say("结果：拒绝写入基线。")
                return gate.EXIT_DRIFT
            atomic_write(path, current)
            gate.say(f"结果：基线已写入 {path}")
        elif findings:
            gate.say("结果：未通过。")
            return gate.EXIT_DRIFT
        else:
            gate.say("结果：通过")
        gate.say(f"  告警 {len(current['diagnostics'])} 条，note {len(current['notes'])} 条，源码抑制（含生成标记）{len(current['source_suppressions'])} 条。")
        return gate.EXIT_OK
    finally:
        if not args.audit_dir:
            if args.keep_audit or args.results_dir:
                gate.say(f"  审计目录保留：{audit}")
            else:
                shutil.rmtree(audit, ignore_errors=True)


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--repo", type=Path, default=Path(__file__).resolve().parent.parent)
    parser.add_argument("--baseline", type=Path, default=Path(BASELINE))
    parser.add_argument("--dotnet")
    directories = parser.add_mutually_exclusive_group()
    directories.add_argument("--audit-dir", help="离线复核同轮 Recommended 归档")
    directories.add_argument("--results-dir", help="把本轮证据保留在指定空目录")
    parser.add_argument("--keep-audit", action="store_true")
    parser.add_argument("--write-baseline", action="store_true")
    parser.add_argument("--force", action="store_true")
    parser.add_argument("--note")
    args = parser.parse_args(argv)
    repo = args.repo.resolve()
    try:
        if (args.force or args.note is not None) and not args.write_baseline:
            raise GateError("--force/--note 仅用于 --write-baseline。")
        gate.ensure_workspace_lock(repo, sys.argv[1:] if argv is None else argv, Path(__file__).resolve())
        return run(repo, repo / args.baseline, args)
    except GateError as error:
        gate.say(f"诊断门禁：{error}")
        return error.exit_code
    except (OSError, ValueError, KeyError, TypeError, IndexError, AttributeError) as error:
        gate.say(f"诊断证据或环境无效（{type(error).__name__}）：{error}")
        return gate.EXIT_INFRA


if __name__ == "__main__":
    sys.exit(main())
