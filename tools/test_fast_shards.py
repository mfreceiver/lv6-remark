"""快检发现、逐片验收与 TRX 合并的离线回归。"""
from collections import Counter
from pathlib import Path
import sys
import unittest
import xml.etree.ElementTree as ET

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'build'))
import fast_shards as shards

T = shards.T


def run_record(index, name=None):
    return ET.fromstring(f"""<TestRun xmlns="{shards.NS}">
      <Times creation="2026-12-22T09:00:00+08:00" queuing="2026-12-22T09:00:00+08:00"
        start="2026-12-22T09:00:0{index}+08:00" finish="2026-12-22T09:00:1{index}+08:00"/>
      <Results><UnitTestResult testId="{index}" executionId="{index}"
        outcome="Passed" testName="{name or f'test({index})'}"/></Results>
      <TestDefinitions><UnitTest id="{index}"><Execution id="{index}"/>
        <TestMethod className="C" name="test"/></UnitTest></TestDefinitions>
      <TestEntries><TestEntry testId="{index}" executionId="{index}"/></TestEntries>
      <ResultSummary outcome="Completed"><Counters total="1" passed="1" executed="1" failed="0"/>
        <Output/></ResultSummary></TestRun>""")


class FastShards(unittest.TestCase):
    def test_plan(self):
        rows = [(shards.TRANSFER, 'R12a'), (shards.TRANSFER, 'R13a'),
                (shards.TRANSFER, 'R14a'), (shards.SETTINGS, 'x'), ('C', 'a'), ('CX', 'b')]
        data = [dict(Class=c, Method=m, DisplayName=m) for c, m in rows]
        classes = {shards.TRANSFER, shards.SETTINGS, 'C'}
        groups = shards.plan(data, classes)
        self.assertEqual([list(c) for _, c in groups],
                         [[(c, m, m) for c, m in rows[i:j]] for i, j in [(0, 2), (2, 4), (4, 5)]])
        with self.assertRaises(ValueError):
            shards.plan(data, classes | {'missing'})
        with self.assertRaises(ValueError):
            shards.plan(data[2:], classes)
        with self.assertRaises(ValueError):
            shards.plan(data + data[:1], classes)

    def test_merge(self):
        runs = [run_record(i) for i in (1, 0, 2)]
        root = shards.merge(runs)
        shards.validate(root, Counter(('C', 'test', f'test({i})') for i in range(3)))
        self.assertEqual(len(root.find(T + 'TestEntries')), 3)
        self.assertIsNone(root.find('.//' + T + 'Output'))
        self.assertEqual(root.find(T + 'Times').get('start'), '2026-12-22T09:00:00+08:00')
        self.assertEqual(root.find(T + 'Times').get('finish'), '2026-12-22T09:00:12+08:00')

    def test_reject_corruption(self):
        for node, key, value in [('ResultSummary', 'outcome', 'Failed'), ('Counters', 'total', '2'),
                                 ('UnitTestResult', 'outcome', 'NotExecuted'),
                                 ('UnitTestResult', 'testName', 'test(2)'),
                                 ('TestMethod', 'className', 'other'), ('TestMethod', 'name', 'other'),
                                 ('Counters', 'aborted', '1'), ('TestEntry', 'testId', 'wrong'),
                                 ('Execution', 'id', 'wrong')]:
            with self.subTest(node=node, key=key):
                root = run_record(0)
                root.find('.//' + T + node).set(key, value)
                with self.assertRaises((KeyError, ValueError)):
                    shards.validate(root, Counter({('C', 'test', 'test(0)'): 1}))

    def test_duplicate_replacing_other_case(self):
        root = shards.merge([run_record(0), run_record(1)])
        root.find(T + 'Results')[1].set('testName', 'test(0)')
        with self.assertRaises(ValueError):
            shards.validate(root, Counter(('C', 'test', f'test({i})') for i in range(2)))

    def test_infinity_display_name_matches_trx_text(self):
        for symbol, trx_text in (('∞', 'Infinity'), ('-∞', '-Infinity')):
            with self.subTest(symbol=symbol):
                root = run_record(0, f'test(fontSize: {trx_text})')
                expected = Counter({('C', 'test', f'test(fontSize: {symbol})'): 1})
                shards.validate(root, expected)


if __name__ == '__main__':
    unittest.main()
