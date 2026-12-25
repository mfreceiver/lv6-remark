from copy import deepcopy
import unittest

import compare_coverage as coverage


def sample():
    branches = [dict(Line=3, Offset=2, EndOffset=i + 5, Path=i, Ordinal=i, Hits=0) for i in range(2)]
    return {'app': {'file': {'type': {'method': {'Lines': {'1': 2}, 'Branches': branches}}}}}


def body(part):
    return part['app']['file']['type']['method']


class CoverageTests(unittest.TestCase):
    def test_complementary_branches_without_visible_line(self):
        a, b, c = sample(), sample(), sample()
        body(a)['Branches'][0]['Hits'] = 1
        body(b)['Branches'][1]['Hits'] = 2
        body(b)['Branches'].reverse()
        merged = coverage.combine([a, b, c])
        self.assertEqual([1, 1], [v['Hits'] for v in body(merged)['Branches']])
        self.assertEqual(1, body(merged)['Lines']['1'])
        self.assertEqual(2, len(coverage.compare(c, merged)))
        self.assertEqual([], coverage.compare(merged, coverage.combine([merged, b, c])))

    def test_reject_drift(self):
        for key in coverage.BRANCH:
            data = sample()
            body(data)['Branches'][0][key] += 1
            with self.subTest(key=key), self.assertRaises(ValueError):
                coverage.combine([sample(), sample(), data])

    def test_reject_bad_evidence(self):
        a, b, c = sample(), sample(), sample()
        body(a)['Branches'].append(deepcopy(body(a)['Branches'][0]))
        body(b)['Lines']['1'] = -1
        body(c)['Lines'].clear()
        for bad in (a, b, c, {}):
            with self.assertRaises(ValueError):
                coverage.compare(sample(), bad)
        with self.assertRaises(ValueError):
            coverage.unique([('key', 0), ('key', 0)])


if __name__ == '__main__':
    unittest.main()
