"""在门禁锁内分片运行无覆盖率的应用快检。原始 TRX 是汇总的唯一来源。"""
from collections import Counter
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime
import json
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET

SUITE = 'Lv6.Remark.Tests'
SOURCE = Path('tests', SUITE, 'bin/x64/Release/net10.0')
DLL = SUITE + '.dll'
TRANSFER = SUITE + '.Browser.BrowserTransferInputTests'
SETTINGS = SUITE + '.Browser.BrowserSettingsTests'
NS = 'http://microsoft.com/schemas/VisualStudio/TeamTest/2010'
ET.register_namespace('', NS)
T = '{' + NS + '}'


def plan(discovered, classes):
    """按精确类名选择，再按方法分配。独立于 VSTest 表达式计算预期清单。"""
    cases = [r for r in discovered if r['Class'] in classes]
    if {r['Class'] for r in cases} != classes or not {TRANSFER, SETTINGS} <= classes:
        raise ValueError('快检类清单与本轮发现结果不匹配')
    expected = [Counter() for _ in range(3)]
    for r in cases:
        cls, method = r['Class'], r['Method']
        if cls == TRANSFER:
            i = 0 if method.startswith(('R12', 'R13')) else 1
        else:
            i = 1 if cls == SETTINGS else 2
        expected[i][cls, method, r['DisplayName']] += 1
    if any(n != 1 for group in expected for n in group.values()):
        raise ValueError('发现同名用例，无法逐项验证分片，请使用串行快检')
    if not all(expected):
        raise ValueError('快检分片为空')
    prefix = 'FullyQualifiedName~' + TRANSFER + '.R'
    exclude = prefix.replace('~', '!~')
    filters = [
        f'{prefix}12|{prefix}13',
        f'(FullyQualifiedName~{TRANSFER}.&{exclude}12&{exclude}13)|FullyQualifiedName~{SETTINGS}.',
        '|'.join('FullyQualifiedName~' + c + '.' for c in sorted(classes - {TRANSFER, SETTINGS})),
    ]
    return list(zip(filters, expected, strict=True))


def normalize_test_name(name):
    """VSTest 发现输出用 ∞，TRX 却写成 Infinity；两边按同一文本比较。"""
    return name.replace('∞', 'Infinity')


def validate(root, expected):
    expected = Counter({
        (cls, method, normalize_test_name(name)): count
        for (cls, method, name), count in expected.items()
    })
    summary = root.find(T + 'ResultSummary')
    if summary is None or summary.get('outcome') != 'Completed':
        raise ValueError('分片没有正常结束')
    counters = summary.find(T + 'Counters').attrib
    for key in ('total', 'executed', 'passed', 'failed'):
        if int(counters[key]) != (0 if key == 'failed' else expected.total()):
            raise ValueError(f'分片计数错误 {key}={counters[key]}')
    if any(int(v) for k, v in counters.items() if k not in ('total', 'executed', 'passed')):
        raise ValueError('分片有异常计数')
    definitions = {}
    for test in root.find(T + 'TestDefinitions'):
        method = test.find(T + 'TestMethod')
        key = test.attrib['id'], test.find(T + 'Execution').attrib['id']
        if key in definitions:
            raise ValueError(f'重复定义 {key}')
        definitions[key] = method.attrib['className'], method.attrib['name']
    entries = Counter((e.attrib['testId'], e.attrib['executionId']) for e in root.find(T + 'TestEntries'))
    if entries != Counter(definitions.keys()):
        raise ValueError('TRX 测试索引与定义不一致')
    actual = Counter()
    for result in root.find(T + 'Results'):
        if result.get('outcome') != 'Passed':
            raise ValueError(f'用例未通过 {result.get("testName")}')
        key = result.attrib['testId'], result.attrib['executionId']
        actual[definitions.pop(key) + (normalize_test_name(result.attrib['testName']),)] += 1
    if definitions or actual != expected:
        raise ValueError(f'分片清单不一致，缺少 {expected - actual}，多出 {actual - expected}')


def merge(runs):
    """保留各片原件，汇总用最早开始到最晚结束的区间。"""
    root = runs[0]
    times = root.find(T + 'Times')
    for key in ('creation', 'queuing', 'start', 'finish'):
        choose = max if key == 'finish' else min
        times.set(key, choose((r.find(T + 'Times').attrib[key] for r in runs),
                              key=datetime.fromisoformat))
    summary = root.find(T + 'ResultSummary')
    counts = summary.find(T + 'Counters')
    for run in runs[1:]:
        for name in ('Results', 'TestDefinitions', 'TestEntries'):
            root.find(T + name).extend(run.find(T + name))
        other = run.find(T + 'ResultSummary').find(T + 'Counters')
        for key in counts.keys():
            counts.set(key, str(int(counts.get(key)) + int(other.attrib[key])))
    # 单片的输出和采集器消息仅属于原件。
    for child in list(summary):
        if child is not counts:
            summary.remove(child)
    return root


def run_shard(job):
    folder, expression = job
    folder.mkdir()
    with tempfile.TemporaryDirectory(dir=folder) as tmp:
        binary = Path(tmp) / 'bin'
        shutil.copytree(SOURCE, binary)
        cmd = ['dotnet', 'vstest', str(binary / DLL), '--Settings:build/test.runsettings',
               '--TestCaseFilter:' + expression, '--ResultsDirectory:' + str(folder),
               '--Logger:trx;LogFileName=app.trx',
               '--Blame:CollectHangDump;TestTimeout=10m;HangDumpType=None']
        with (folder / 'output.txt').open('w') as log:
            return subprocess.run(cmd, stdout=log, stderr=subprocess.STDOUT).returncode


def main(results, classes):
    evidence = Path(tempfile.mkdtemp(prefix='fast-shards-', dir=results))
    print(f'快检分片证据 {evidence}', flush=True)
    data = subprocess.check_output(['dotnet', str(SOURCE / DLL), '-list', 'full/json',
                                    '-preEnumerateTheories'], timeout=120)
    (evidence / 'discovery.json').write_bytes(data)
    groups = plan(json.loads(data), classes)
    jobs = [(evidence / str(i), expr) for i, (expr, _) in enumerate(groups)]
    # 保持在 check-report.py 持锁监管的同一进程组，取消时由监管者清理整组。
    with ThreadPoolExecutor(max_workers=3) as pool:
        codes = list(pool.map(run_shard, jobs))
    for (folder, _), code in zip(jobs, codes):
        print(f'分片 {folder.name} 退出码 {code}')
        print((folder / 'output.txt').read_text(errors='replace'))
    if any(codes):
        raise ValueError('快检分片运行失败')
    runs = []
    for (folder, _), (_, expected) in zip(jobs, groups):
        root = ET.parse(folder / 'app.trx').getroot()
        validate(root, expected)
        runs.append(root)
    combined = merge(runs)
    validate(combined, sum((cases for _, cases in groups), Counter()))
    ET.ElementTree(combined).write(results / (SUITE + '.trx'), encoding='utf-8', xml_declaration=True)


if __name__ == '__main__':
    main(Path(sys.argv[1]), set(sys.argv[2:]))
